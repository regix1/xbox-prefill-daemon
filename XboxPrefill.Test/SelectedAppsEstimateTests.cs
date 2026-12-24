using System.Reflection;
using System.Runtime.CompilerServices;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

/// <summary>
/// The size estimate the panel shows before a prefill must leave out a game already prefilled at its current
/// version, and still count a game that was never prefilled.
/// </summary>
public sealed class SelectedAppsEstimateTests : IDisposable
{
    private const long PackageSize = 2097153;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("xbox-estimate-");

    public void Dispose() => _directory.Delete(true);

    [Fact]
    public async Task GameAlreadyPrefilledAtItsCurrentVersionIsNotCountedInTheEstimate()
    {
        var records = new AppInfoHandler(
            Path.Combine(_directory.FullName, "success.json"),
            (source, target) => File.Move(source, target, true));
        // OWNED was prefilled at the version the package service still reports.
        records.MarkDownloadAsSuccessful(new AppInfo { AppId = "OWNED", BuildVersion = "revision-1" });
        using var clients = CreateClients();
        var api = CreateApi(clients, records);

        // An older manager sends no cachedApps key, so the container's own markers decide.
        var status = await api.GetSelectedAppsStatusAsync(null);

        var owned = Assert.Single(status.Apps, app => app.AppId == "OWNED");
        Assert.True(owned.IsUpToDate,
            $"The estimate reports OWNED as not up to date and counts {owned.DownloadSize} bytes for it, although it was prefilled at revision-1.");
        Assert.Equal(0, owned.DownloadSize);
        Assert.False(Assert.Single(status.Apps, app => app.AppId == "NEVER").IsUpToDate);
        Assert.Equal(PackageSize, status.TotalDownloadSize);
    }

    [Fact]
    public async Task GameTheManagerPrefilledAtItsCurrentVersionIsNotCountedInANewContainer()
    {
        // A new container holds no marker of its own.
        var records = new AppInfoHandler(
            Path.Combine(_directory.FullName, "success.json"),
            (source, target) => File.Move(source, target, true));
        using var clients = CreateClients();
        var api = CreateApi(clients, records);

        var status = await api.GetSelectedAppsStatusAsync(
            [new CachedAppInput { AppId = "owned", Revision = "revision-1" }]);

        var owned = Assert.Single(status.Apps, app => app.AppId == "OWNED");
        Assert.True(owned.IsUpToDate);
        Assert.Equal(0, owned.DownloadSize);
        Assert.False(Assert.Single(status.Apps, app => app.AppId == "NEVER").IsUpToDate);
        Assert.Equal(PackageSize, status.TotalDownloadSize);
    }

    [Fact]
    public async Task GameTheManagerHoldsNoRecordForIsCountedEvenWithALocalMarker()
    {
        var records = new AppInfoHandler(
            Path.Combine(_directory.FullName, "success.json"),
            (source, target) => File.Move(source, target, true));
        records.MarkDownloadAsSuccessful(new AppInfo { AppId = "OWNED", BuildVersion = "revision-1" });
        using var clients = CreateClients();
        var api = CreateApi(clients, records);

        // The run decides from the manager's list, so the estimate must too, an empty list included.
        var status = await api.GetSelectedAppsStatusAsync([]);

        var owned = Assert.Single(status.Apps, app => app.AppId == "OWNED");
        Assert.False(owned.IsUpToDate,
            "The estimate trusts the container's marker for OWNED although the manager sent a list without it.");
        Assert.Equal(PackageSize, owned.DownloadSize);
        Assert.Equal(2 * PackageSize, status.TotalDownloadSize);
    }

    private static HttpClientFactory CreateClients()
        => new(AnsiConsole.Console, CreateAccountManager(),
            new CatalogHandler(new[] { "OWNED" }, PackageSize), new CatalogHandler(new[] { "OWNED" }, PackageSize));

    private static XboxPrefillApi CreateApi(HttpClientFactory clients, AppInfoHandler records)
    {
        var xboxApi = new XboxApi(AnsiConsole.Console, clients);
        var manager = (XboxManager)RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
        SetField(manager, "_xboxApi", xboxApi);
        SetField(manager, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));
        SetField(manager, "_appInfoHandler", records);
        var api = new XboxPrefillApi(new SilentLogin());
        SetField(api, "_xboxManager", manager);
        SetField(api, "_isInitialized", true);
        SetField(api, "_selectedAppsCache", new List<string> { "OWNED", "NEVER" });
        return api;
    }

    internal static void SetField(object target, string name, object? value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    internal static XboxAccountManager CreateAccountManager()
    {
        var manager = (XboxAccountManager)Activator.CreateInstance(
            typeof(XboxAccountManager),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: new object[] { AnsiConsole.Console, new SilentLogin() },
            culture: null)!;
        using var signer = XblRequestSigner.CreateNew();
        var account = new XboxAccount
        {
            RefreshToken = "refresh-token",
            RefreshTokenIssuedUtc = DateTime.UtcNow,
            DisplayName = "test-account",
            Xuid = "test-xuid",
            DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
            XboxLiveToken = "title-token",
            XboxLiveUhs = "title-uhs",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(1),
            UpdateToken = "package-token",
            UpdateUhs = "package-uhs",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(manager, account);
        typeof(XboxAccountManager).GetField("_signer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, XblRequestSigner.FromPkcs8Base64(account.DeviceKeyPkcs8));
        return manager;
    }

    private sealed class SilentLogin : IXboxAuthProvider
    {
        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No sign-in was expected.");

        public void CancelPendingRequest() { }
    }
}

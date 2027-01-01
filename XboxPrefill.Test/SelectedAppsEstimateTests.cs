using System.Net;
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

    // A folder in the file's place refuses the read. The list can be read again once the second game is looked up.
    [Fact]
    public async Task ARefusedReadOfTheContainersListCostsThatOneGame()
    {
        string path = Path.Combine(_directory.FullName, "success.json");
        var records = new AppInfoHandler(path, (source, target) => File.Move(source, target, true));
        records.MarkDownloadAsSuccessful(new AppInfo { AppId = "NEVER", BuildVersion = "revision-1" });
        CacheStatusTests.RefuseTheList(path);
        using HttpClientFactory clients = CreateClients(request =>
        {
            if (request.RequestUri!.Query.Contains("bigIds=NEVER", StringComparison.Ordinal) && Directory.Exists(path))
            {
                CacheStatusTests.OpenTheList(path);
            }
            return null;
        });
        XboxPrefillApi api = CreateApi(clients, records);

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync(null);

        AppStatus refused = Assert.Single(status.Apps, app => app.AppId == "OWNED");
        Assert.Equal("size-failed", refused.UnavailableReasonCode);
        Assert.False(refused.IsUpToDate);
        Assert.Equal(0, refused.DownloadSize);
        Assert.True(Assert.Single(status.Apps, app => app.AppId == "NEVER").IsUpToDate);
        Assert.Equal(0, status.TotalDownloadSize);
    }

    [Fact]
    public async Task ARefusedListIsNamedOnceForAnAnswerAndNotReadWithTheManagersList()
    {
        string path = Path.Combine(_directory.FullName, "success.json");
        Directory.CreateDirectory(path);
        var log = new WarningLog();
        using HttpClientFactory clients = CreateClients();
        XboxPrefillApi api = CreateApi(clients, new AppInfoHandler(path, (source, target) => File.Move(source, target, true)), log);

        SelectedAppsStatus fromTheManager = await api.GetSelectedAppsStatusAsync([]);

        Assert.All(fromTheManager.Apps, app => Assert.Null(app.UnavailableReasonCode));
        Assert.Equal(2 * PackageSize, fromTheManager.TotalDownloadSize);
        Assert.Empty(log.Warnings);

        SelectedAppsStatus fromTheContainer = await api.GetSelectedAppsStatusAsync(null);

        Assert.Equal(["size-failed", "size-failed"], fromTheContainer.Apps.Select(app => app.UnavailableReasonCode));
        Assert.Contains(path, Assert.Single(log.Warnings), StringComparison.Ordinal);
    }

    // OWNED has two packages, and Microsoft updates only the second one.
    [Fact]
    public async Task AnUpdateOfALaterPackageCountsInTheEstimateAndTheCacheCheck()
    {
        const long SecondPackageSize = 1024;
        string secondVersion = "revision-2";
        using HttpClientFactory clients = CreateClients(request =>
        {
            Uri uri = request.RequestUri!;
            string? json = null;
            if (uri.Query.Contains("bigIds=OWNED", StringComparison.Ordinal))
            {
                json = """{"Products":[{"ProductId":"OWNED","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[{"ContentId":"content-OWNED"},{"ContentId":"content-second"}]}}}]}]}""";
            }
            else if (uri.AbsolutePath.EndsWith("/content-second", StringComparison.Ordinal))
            {
                json = $$"""{"PackageFound":true,"Version":"{{secondVersion}}","PackageFiles":[{"FileName":"file.bin","FileSize":{{SecondPackageSize}},"RelativeUrl":"/files/second","CdnRootPaths":["https://assets1.xboxlive.com"]}]}""";
            }
            return json == null ? null : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        var records = new AppInfoHandler(
            Path.Combine(_directory.FullName, "success.json"),
            (source, target) => File.Move(source, target, true));
        XboxPrefillApi api = CreateApi(clients, records);
        var packages = new ManifestHandler(AnsiConsole.Console, new XboxApi(AnsiConsole.Console, clients));
        string revision = (await packages.ResolvePackageAsync(
            new AppInfo { AppId = "OWNED", Title = "OWNED" }, new PackageRequestCount(), null, CancellationToken.None)).Version;
        records.MarkDownloadAsSuccessful(new AppInfo { AppId = "OWNED", BuildVersion = revision });
        List<CachedAppInput> stored = [new CachedAppInput { AppId = "OWNED", Revision = revision }];

        Assert.Equal("up to date: True, True, True", await ReadAsync());

        secondVersion = "revision-3";

        Assert.Equal("up to date: False, False, False", await ReadAsync());
        SelectedAppsStatus updated = await api.GetSelectedAppsStatusAsync(stored);
        Assert.Equal(PackageSize + SecondPackageSize, Assert.Single(updated.Apps, app => app.AppId == "OWNED").DownloadSize);

        // The estimate with the manager's list, the estimate with the container's own, and the cache check.
        async Task<string> ReadAsync()
        {
            SelectedAppsStatus fromTheManager = await api.GetSelectedAppsStatusAsync(stored);
            SelectedAppsStatus fromTheContainer = await api.GetSelectedAppsStatusAsync(null);
            CacheStatusResult check = await api.CheckCacheStatusAsync(stored);
            return $"up to date: {Assert.Single(fromTheManager.Apps, app => app.AppId == "OWNED").IsUpToDate}, "
                + $"{Assert.Single(fromTheContainer.Apps, app => app.AppId == "OWNED").IsUpToDate}, {Assert.Single(check.Apps).IsUpToDate}";
        }
    }

    private static HttpClientFactory CreateClients(Func<HttpRequestMessage, HttpResponseMessage?>? overrideResponse = null)
    {
        HttpMessageHandler Catalog() => new ApiAuthAndTimeoutTests.CatalogOverrideHandler(
            new CatalogHandler(new[] { "OWNED" }, PackageSize), overrideResponse ?? (_ => null));
        return new HttpClientFactory(AnsiConsole.Console, CreateAccountManager(), Catalog(), Catalog());
    }

    private static XboxPrefillApi CreateApi(HttpClientFactory clients, AppInfoHandler records, IPrefillProgress? progress = null)
    {
        var xboxApi = new XboxApi(AnsiConsole.Console, clients);
        var manager = (XboxManager)RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
        SetField(manager, "_xboxApi", xboxApi);
        SetField(manager, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));
        SetField(manager, "_appInfoHandler", records);
        var api = new XboxPrefillApi(new SilentLogin(), progress);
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

    /// <summary>
    /// Keeps the warnings of an answer. The interface is named again, or a call through it would reach the base class's
    /// empty method.
    /// </summary>
    internal sealed class WarningLog : NullProgress, IPrefillProgress
    {
        public List<string> Warnings { get; } = new();

        public new void OnLog(LogLevel level, string message)
        {
            if (level == LogLevel.Warning) { Warnings.Add(message); }
        }
    }

    private sealed class SilentLogin : IXboxAuthProvider
    {
        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No sign-in was expected.");

        public void CancelPendingRequest() { }
    }
}

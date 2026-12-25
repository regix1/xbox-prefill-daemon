using System.Reflection;
using System.Runtime.CompilerServices;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// When a game is abandoned because the cache gave back nothing (the usual cause: the cache-domain group for the
/// Xbox content host is not enabled), the run the manager reads must say so. A failed game with no reason and the
/// generic run reason <c>download-failed</c> leave the user with no hint of what to fix.
/// </summary>
public sealed class DeadCacheReasonTests
{
    private const string GameId = "GAME";
    private const long PackageSize = 128L * 1024 * 1024;

    [Fact]
    public async Task GameAbandonedAgainstADeadCacheTellsTheManagerWhy()
    {
        var protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        using var clients = new HttpClientFactory(AnsiConsole.Console, CreateAccountManager(),
            new CatalogHandler(new[] { GameId }, PackageSize), new CatalogHandler(new[] { GameId }, PackageSize));
        var xboxApi = new XboxApi(AnsiConsole.Console, clients);
        var manifests = new ManifestHandler(AnsiConsole.Console, xboxApi);
        var records = Path.Combine(Path.GetTempPath(), $"xbox-dead-cache-{Guid.NewGuid():N}.json");
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(requestsToFail: int.MaxValue);
        var download = typeof(XboxManager).GetMethod("DownloadMultipleAppsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await using var commands = new SocketCommandInterface(0, protocol, async (run, token) =>
        {
            // The run's own manager, as a session builds it for each run, with the cache and Xbox services faked.
            var console = new ApiConsoleAdapter(new SilentLogin(), run);
            using var handler = new DownloadHandler(console, run, cache, "10.0.0.1");
            var manager = (XboxManager)RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
            SetField(manager, "_run", run);
            SetField(manager, "_progress", run);
            SetField(manager, "_ansiConsole", console);
            SetField(manager, "_downloadHandler", handler);
            SetField(manager, "_xboxApi", xboxApi);
            SetField(manager, "_manifestHandler", manifests);
            SetField(manager, "_appInfoHandler", new AppInfoHandler(records, (source, target) => File.Move(source, target, true)));
            SetNew(manager, "_downloadArgs");
            SetNew(manager, "_prefillSummaryResult");
            await (Task)download.Invoke(manager, new object[] { false, false, run.Options.AppIds!.ToList(), false, false, token })!;
        });

        try
        {
            var start = await commands.HandleCommandAsync(ConcurrentPrefillTests.Start(GameId, protocol), CancellationToken.None);
            Assert.True(start.Success, start.Error);
            var owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
                .GetField("_prefillOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(commands)!;
            await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);

            var page = await commands.HandleCommandAsync(new CommandRequest
            {
                Type = "get-operation",
                Parameters = new() { ["operationId"] = GameId, ["daemonInstanceId"] = protocol.DaemonInstanceId }
            }, CancellationToken.None);
            var operation = Assert.IsType<OperationPage>(page.Data);
            var game = Assert.Single(operation.Items, item => item.AppId == GameId);
            Assert.True(cache.RequestCount > 0,
                $"The download never reached the cache, so the trigger did not run (run {operation.Operation.State}/" +
                $"{operation.Operation.Reason}, game {game.State}/{game.Result}/{game.Reason}).");
            Assert.Equal("failed", operation.Operation.State);
            Assert.Equal("failed", game.Result);
            Assert.True(game.Reason != null || operation.Operation.Reason != "download-failed",
                $"The game abandoned against a cache that returned nothing ended with item reason '{game.Reason ?? "null"}' " +
                $"and run reason '{operation.Operation.Reason}', so the manager can only show a generic download failure " +
                "and the cache-domain advice never reaches the user.");
        }
        finally
        {
            File.Delete(records);
        }
    }

    private static void SetField(object target, string name, object? value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void SetNew(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(target, Activator.CreateInstance(field.FieldType));
    }

    private static XboxAccountManager CreateAccountManager()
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
        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No sign-in was expected.");

        public void CancelPendingRequest() { }
    }
}

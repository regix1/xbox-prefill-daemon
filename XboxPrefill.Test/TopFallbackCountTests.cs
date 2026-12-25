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
/// A Top prefill asks for a count. When Microsoft's most-played ranking cannot be read, the run falls back to
/// the owned library, and it must still stop at the requested count instead of taking every owned game.
/// </summary>
public sealed class TopFallbackCountTests
{
    private const int TopCount = 2;
    private static readonly string[] Library = { "G1", "G2", "G3", "G4", "G5" };

    [Fact]
    public async Task TopRunWithoutTheRankingStopsAtTheRequestedCount()
    {
        var protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        var records = Path.Combine(Path.GetTempPath(), $"xbox-top-fallback-{Guid.NewGuid():N}.json");
        using var clients = new HttpClientFactory(AnsiConsole.Console, CreateAccountManager(),
            new CatalogHandler(Library, 1024), new CatalogHandler(Library, 1024));
        using var rankingClient = new HttpClient(new RankingUnavailableHandler());
        XboxManager session = CreateSession(clients, records);
        SetField(session, "_trendingTitlesProvider", new XboxTrendingTitlesProvider(AnsiConsole.Console, rankingClient));

        await using var commands = new SocketCommandInterface(0, protocol, session.DownloadMultipleAppsAsync);
        try
        {
            // Every owned game is already in the cache, so the run only selects and checks them.
            var cachedApps = "[" + string.Join(",", Library.Select(id => $"{{\"appId\":\"{id}\",\"revision\":\"revision-1\"}}")) + "]";
            var start = await commands.HandleCommandAsync(new CommandRequest
            {
                Id = "top-run",
                Type = "prefill",
                Parameters = new()
                {
                    ["protocolVersion"] = "2",
                    ["daemonInstanceId"] = protocol.DaemonInstanceId,
                    ["selection"] = "top",
                    ["topCount"] = TopCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["maxConcurrency"] = "1",
                    ["cachedApps"] = cachedApps
                }
            }, CancellationToken.None);
            Assert.True(start.Success, start.Error);
            var owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
                .GetField("_prefillOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(commands)!;
            await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);

            var page = await commands.HandleCommandAsync(new CommandRequest
            {
                Type = "get-operation",
                Parameters = new() { ["operationId"] = "top-run", ["daemonInstanceId"] = protocol.DaemonInstanceId }
            }, CancellationToken.None);
            var operation = Assert.IsType<OperationPage>(page.Data);
            Assert.Equal("completed", operation.Operation.State);
            Assert.True(operation.TotalItems <= TopCount,
                $"A Top {TopCount} run without the ranking selected {operation.TotalItems} games " +
                $"({string.Join(", ", operation.Items.Select(item => item.AppId))}): the whole owned library instead of the requested count.");
        }
        finally
        {
            File.Delete(records);
        }
    }

    /// <summary>A signed-in session whose library, catalog and packages come from <paramref name="clients"/>.</summary>
    internal static XboxManager CreateSession(HttpClientFactory clients, string records)
    {
        var xboxApi = new XboxApi(AnsiConsole.Console, clients);
        var session = (XboxManager)RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
        SetField(session, "_authProvider", new SilentLogin());
        SetField(session, "_xboxApi", xboxApi);
        SetField(session, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));
        SetField(session, "_appInfoHandler", new AppInfoHandler(records, (source, target) => File.Move(source, target, true)));
        SetField(session, "_httpClientFactory", clients);
        return session;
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

    /// <summary>Microsoft's most-played page cannot be reached.</summary>
    private sealed class RankingUnavailableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("Most-played page unreachable");
    }

    private sealed class SilentLogin : IXboxAuthProvider
    {
        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No sign-in was expected.");

        public void CancelPendingRequest() { }
    }
}

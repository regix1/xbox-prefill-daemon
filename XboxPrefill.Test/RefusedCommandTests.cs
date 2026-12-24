using System.Net;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Xbox Live can refuse the tokens while a list loads, not only inside a run. The daemon must then say that it is
/// signed out and drop the tokens, or every retry sends them again.
/// </summary>
public sealed class RefusedCommandTests
{
    private const string LibraryPath = "titlehistory";
    private const string PackagePath = "GetBasePackage";

    [Theory]
    [InlineData("get-owned-games", LibraryPath)]
    [InlineData("get-cdn-info", LibraryPath)]
    [InlineData("get-cdn-info", PackagePath)]
    [InlineData("get-selected-apps-status", LibraryPath)]
    [InlineData("get-selected-apps-status", PackagePath)]
    [InlineData("check-cache-status", LibraryPath)]
    public async Task ACommandXboxLiveRefusesSignsTheDaemonOut(string type, string refusedPath)
    {
        string records = Path.Combine(Path.GetTempPath(), $"xbox-refused-{Guid.NewGuid():N}.json");
        XboxAccountManager account = TopFallbackCountTests.CreateAccountManager();
        int saves = 0;
        // Keeps the shared account file out of this test.
        TopFallbackCountTests.SetField(account, "_save", (Action)(() => saves++));
        using var clients = new HttpClientFactory(AnsiConsole.Console, account,
            new RefusingHandler(refusedPath), new CatalogHandler(new[] { "G1" }, 1024));
        XboxManager session = TopFallbackCountTests.CreateSession(clients, records);
        TopFallbackCountTests.SetField(session, "_accountManager", account);
        var api = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        TopFallbackCountTests.SetField(api, "_xboxManager", session);
        TopFallbackCountTests.SetField(api, "_isInitialized", true);
        TopFallbackCountTests.SetField(api, "_selectedAppsCache", new List<string> { "G1" });
        // Never disposed through the api: the session holds no download handler.
        var protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        var commands = new SocketCommandInterface(0, protocol, (_, _) => Task.CompletedTask);
        TopFallbackCountTests.SetField(commands, "_api", api);
        try
        {
            CommandResponse reply = await commands.HandleCommandAsync(new CommandRequest
            {
                Id = "refused",
                Type = type,
                Parameters = new() { ["cachedApps"] = type == "check-cache-status" ? "[{\"appId\":\"G1\"}]" : "[]" }
            }, CancellationToken.None);

            Assert.False(reply.Success, $"{type} answered success although Xbox Live refused the tokens.");
            Assert.True(reply.RequiresLogin);
            Assert.Equal("auth-lost", reply.ErrorCode);
            Assert.True(account.TokensAreExpired());
            Assert.True(account.HasRefreshToken);
            Assert.Equal(1, saves);
            CommandResponse status = await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
            Assert.False(Assert.IsType<StatusData>(status.Data).IsLoggedIn);
        }
        finally
        {
            TopFallbackCountTests.SetField(commands, "_api", null);
            await commands.DisposeAsync();
            File.Delete(records);
        }
    }

    private sealed class RefusingHandler(string path) : DelegatingHandler(new CatalogHandler(new[] { "G1" }, 1024))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.AbsolutePath.Contains(path, StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))
                : base.SendAsync(request, cancellationToken);
    }
}

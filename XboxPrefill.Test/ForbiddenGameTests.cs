using System.Net;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

/// <summary>
/// Xbox Live can answer 403 for one game while the sign-in is good. That game fails; the daemon signs out only when
/// every package request of the command was answered 403 and no deadline cut the command short.
/// </summary>
public sealed class ForbiddenGameTests
{
    [Theory]
    [InlineData("get-cdn-info")]
    [InlineData("get-selected-apps-status")]
    [InlineData("check-cache-status")]
    public async Task AForbiddenPackageBesideAnUnavailableOneKeepsTheSignIn(string type)
    {
        XboxAccountManager account = SelectedAppsEstimateTests.CreateAccountManager();
        // Keeps the shared account file out of this test.
        SelectedAppsEstimateTests.SetField(account, "_save", (Action)(() => { }));
        using var packages = new PackageStatusHandler("G1", "G2");
        using var clients = new HttpClientFactory(AnsiConsole.Console, account, packages, new CatalogHandler(["G1", "G2"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["G1", "G2"]);
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
        SelectedAppsEstimateTests.SetField(commands, "_api", api);

        CommandResponse reply = await commands.HandleCommandAsync(new CommandRequest
        {
            Id = "list",
            Type = type,
            Parameters = new()
            {
                ["cachedApps"] = type == "check-cache-status"
                    ? "[{\"appId\":\"G1\"},{\"appId\":\"G2\"}]"
                    : "[]"
            }
        }, CancellationToken.None);
        CommandResponse status = await commands.HandleCommandAsync(
            new CommandRequest { Id = "status", Type = "status" },
            CancellationToken.None);

        Assert.True(reply.Success, reply.Error);
        Assert.Null(reply.ErrorCode);
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn);
        if (reply.Data is CdnInfoResult list)
        {
            Assert.Empty(list.Apps);
        }
    }

    [Theory]
    [InlineData("G1", false)]
    [InlineData("G1,G2", true)]
    public async Task CheckCacheStatusV2WithAForbiddenGameSignsOutOnlyWhenAllAreForbidden(string forbidden, bool signedOut)
    {
        XboxAccountManager account = SelectedAppsEstimateTests.CreateAccountManager();
        SelectedAppsEstimateTests.SetField(account, "_save", (Action)(() => { }));
        using var packages = new PackageStatusHandler(forbidden, "");
        using var clients = new HttpClientFactory(AnsiConsole.Console, account, packages, new CatalogHandler(["G1", "G2"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["G1", "G2"]);
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
        SelectedAppsEstimateTests.SetField(commands, "_api", api);

        CommandResponse reply = await commands.HandleCommandAsync(new CommandRequest
        {
            Id = "cache-v2",
            Type = "check-cache-status",
            Parameters = new()
            {
                ["cachedApps"] = "[{\"appId\":\"G1\",\"revision\":\"revision-0\"},{\"appId\":\"G2\",\"revision\":\"revision-0\"}]",
                ["cacheStatusVersion"] = "2",
                ["expiresAtUtc"] = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O")
            }
        }, CancellationToken.None);
        CommandResponse status = await commands.HandleCommandAsync(
            new CommandRequest { Id = "status", Type = "status" },
            CancellationToken.None);

        Assert.Equal(!signedOut, reply.Success);
        Assert.Equal(signedOut ? "auth-lost" : null, reply.ErrorCode);
        Assert.Equal(!signedOut, Assert.IsType<StatusData>(status.Data).IsLoggedIn);
        if (!signedOut)
        {
            CacheStatusResult result = Assert.IsType<CacheStatusResult>(reply.Data);
            AppCacheStatus g1 = Assert.Single(result.Apps, app => app.AppId == "G1");
            AppCacheStatus g2 = Assert.Single(result.Apps, app => app.AppId == "G2");
            Assert.Equal(CacheOutcome.Unknown, g1.Outcome);
            Assert.Equal(CacheReason.InspectionFailed, g1.Reason);
            Assert.Equal(CacheOutcome.Outdated, g2.Outcome);
        }
    }

    [Theory]
    [InlineData("G1", false)]
    [InlineData("G1,G2", true)]
    public async Task ARunWithAForbiddenGameGoesOn(string forbidden, bool signedOut)
    {
        using var packages = new PackageStatusHandler(forbidden, "");
        using var clients = new HttpClientFactory(
            AnsiConsole.Console,
            SelectedAppsEstimateTests.CreateAccountManager(),
            packages,
            new CatalogHandler(["G1", "G2"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, []);
        using var budget = new RequestBudget(1);
        var run = new PrefillRun("run", new PrefillProtocol(1), new RunOptions
        {
            AppIds = ["G1", "G2"],
            MaxConcurrency = 1,
            CachedApps = [new CachedAppInput { AppId = "G2", Revision = "revision-1" }]
        }, budget, new ItemClaims(), NullProgress.Instance);

        Exception? ended = await Record.ExceptionAsync(() => api.PrefillAsync(run, CancellationToken.None));

        Assert.Equal(signedOut, ended is XboxLoginException);
        IReadOnlyList<RunItemSnapshot> items = run.Progress.GetPage().Items;
        Assert.Equal("failed", Assert.Single(items, item => item.AppId == "G1").Result);
        Assert.Equal(signedOut ? "failed" : "already_cached", Assert.Single(items, item => item.AppId == "G2").Result);
    }

    [Fact]
    public async Task CheckCacheStatusDeadlineAfterAForbiddenGameReturnsPartialStatus()
    {
        DateTimeOffset start = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var clock = new CacheStatusClock(start);
        XboxAccountManager account = SelectedAppsEstimateTests.CreateAccountManager();
        SelectedAppsEstimateTests.SetField(account, "_save", (Action)(() => { }));
        using var packages = new PackageStatusHandler("G1", "");
        // The time runs out while the second game is read, after the refusal of the first one was counted.
        using var catalog = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(new CatalogHandler(["G1", "G2"], 1024), request =>
        {
            if (request.RequestUri!.Query.Contains("bigIds=G2", StringComparison.Ordinal)) { clock.Advance(TimeSpan.FromSeconds(8)); }
            return null;
        });
        using var clients = new HttpClientFactory(AnsiConsole.Console, account, packages, catalog);
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["G1", "G2"]);
        SelectedAppsEstimateTests.SetField(api, "_clock", clock);

        CacheStatusResult result = await api.CheckCacheStatusAsync(
            [
                new CachedAppInput { AppId = "G1", Revision = "revision-1" },
                new CachedAppInput { AppId = "G2", Revision = "revision-1" }
            ],
            CancellationToken.None,
            start.AddSeconds(10),
            version: 2);

        Assert.Equal(1, packages.ForbiddenRequests);
        Assert.Equal(2, result.Apps.Count);
        Assert.All(result.Apps, app => Assert.Equal(CacheOutcome.Unknown, app.Outcome));
        Assert.Equal(CacheReason.InspectionFailed, Assert.Single(result.Apps, app => app.AppId == "G1").Reason);
        Assert.Equal(CacheReason.DeadlineReached, Assert.Single(result.Apps, app => app.AppId == "G2").Reason);
    }

    internal sealed class PackageStatusHandler(
        string forbidden,
        string unavailable) : DelegatingHandler(new CatalogHandler(["G1", "G2"], 1024))
    {
        private int _forbiddenRequests;

        public int ForbiddenRequests => Volatile.Read(ref _forbiddenRequests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string game = request.RequestUri!.AbsolutePath.Split("content-").Last();
            if (forbidden.Split(',').Contains(game))
            {
                Interlocked.Increment(ref _forbiddenRequests);
                return Task.FromResult(SharedLoginFolderTests.XboxAccounts.Refusal(HttpStatusCode.Forbidden));
            }
            if (game == unavailable)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}

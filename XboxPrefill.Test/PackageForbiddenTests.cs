using System.Net;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

public sealed class PackageForbiddenTests
{
    private const string ForbiddenA = "A_FORBIDDEN";
    private const string ForbiddenB = "B_FORBIDDEN";
    private const string UnauthorizedA = "A_UNAUTHORIZED";
    private const string AllowedB = "B_ALLOWED";

    [Fact(Timeout = 30_000)]
    public async Task PackageForbiddenSignsOutOnlyWhenEveryPackageRequestIsForbidden()
    {
        List<string> failures = new List<string>();
        CommandRequest[] commandsToRun =
        [
            new CommandRequest { Id = "cdn", Type = "get-cdn-info" },
            new CommandRequest { Id = "status-apps", Type = "get-selected-apps-status", Parameters = new() { ["cachedApps"] = "[]" } },
            new CommandRequest
            {
                Id = "cache-v2",
                Type = "check-cache-status",
                Parameters = new() { ["cachedApps"] = "[]", ["cacheStatusVersion"] = "2", ["expiresAtUtc"] = DateTimeOffset.UtcNow.AddMinutes(1).ToString("O") }
            }
        ];

        foreach (CommandRequest template in commandsToRun)
        {
            string[] mixedApps = [ForbiddenA, AllowedB];
            CommandRequest mixedRequest = WithCachedApps(template, mixedApps);
            (CommandResponse reply, bool isLoggedIn, bool tokensExpired, int saves) = await RunAsync(
                mixedApps,
                new Dictionary<string, HttpStatusCode>(StringComparer.OrdinalIgnoreCase) { [ForbiddenA] = HttpStatusCode.Forbidden },
                mixedRequest);

            if (reply.RequiresLogin || reply.ErrorCode == "auth-lost" || !isLoggedIn || tokensExpired || saves != 0)
            {
                failures.Add($"partial 403 {template.Type}: success={reply.Success}, errorCode={reply.ErrorCode ?? "<null>"}, requiresLogin={reply.RequiresLogin}, isLoggedIn={isLoggedIn}, tokensExpired={tokensExpired}, saves={saves}");
            }
            else if (template.Type == "get-cdn-info")
            {
                CdnInfoResult cdn = Assert.IsType<CdnInfoResult>(reply.Data);
                if (!cdn.Apps.Any(app => app.AppId == AllowedB))
                {
                    failures.Add("partial 403 get-cdn-info: allowed game missing");
                }
            }
            else if (template.Type == "get-selected-apps-status")
            {
                SelectedAppsStatus appsStatus = Assert.IsType<SelectedAppsStatus>(reply.Data);
                if (!appsStatus.Apps.Any(app => app.AppId == AllowedB && app.DownloadSize == 1024))
                {
                    failures.Add("partial 403 get-selected-apps-status: allowed game size missing");
                }
            }
            else if (template.Type == "check-cache-status")
            {
                CacheStatusResult cacheResult = Assert.IsType<CacheStatusResult>(reply.Data);
                if (!cacheResult.Apps.Any(app => app.AppId == AllowedB && app.Outcome == CacheOutcome.Outdated))
                {
                    failures.Add("partial 403 check-cache-status: allowed game missing or not outdated");
                }
                if (!cacheResult.Apps.Any(app => app.AppId == ForbiddenA && app.Outcome == CacheOutcome.Unknown))
                {
                    failures.Add("partial 403 check-cache-status: forbidden game not unknown");
                }
            }

            string[] allForbiddenTwo = [ForbiddenA, ForbiddenB];
            CommandRequest allTwoRequest = WithCachedApps(template, allForbiddenTwo);
            (reply, isLoggedIn, tokensExpired, saves) = await RunAsync(
                allForbiddenTwo,
                new Dictionary<string, HttpStatusCode>(StringComparer.OrdinalIgnoreCase)
                {
                    [ForbiddenA] = HttpStatusCode.Forbidden,
                    [ForbiddenB] = HttpStatusCode.Forbidden
                },
                allTwoRequest);
            AssertSignedOut($"all 403 (2 games) {template.Type}", reply, isLoggedIn, tokensExpired, saves, failures);

            string[] allForbiddenOne = [ForbiddenA];
            CommandRequest allOneRequest = WithCachedApps(template, allForbiddenOne);
            (reply, isLoggedIn, tokensExpired, saves) = await RunAsync(
                allForbiddenOne,
                new Dictionary<string, HttpStatusCode>(StringComparer.OrdinalIgnoreCase) { [ForbiddenA] = HttpStatusCode.Forbidden },
                allOneRequest);
            AssertSignedOut($"all 403 (1 game) {template.Type}", reply, isLoggedIn, tokensExpired, saves, failures);

            string[] mixedUnauthorized = [UnauthorizedA, AllowedB];
            CommandRequest unauthRequest = WithCachedApps(template, mixedUnauthorized);
            (reply, isLoggedIn, tokensExpired, saves) = await RunAsync(
                mixedUnauthorized,
                new Dictionary<string, HttpStatusCode>(StringComparer.OrdinalIgnoreCase) { [UnauthorizedA] = HttpStatusCode.Unauthorized },
                unauthRequest);
            AssertSignedOut($"partial 401 {template.Type}", reply, isLoggedIn, tokensExpired, saves, failures);
        }

        Assert.True(
            failures.Count == 0,
            "Xbox package HTTP 403 handling broke sign-out rules: " + string.Join("; ", failures));
    }

    private static CommandRequest WithCachedApps(CommandRequest template, IReadOnlyList<string> appIds)
    {
        Dictionary<string, string>? parameters = template.Parameters == null
            ? null
            : new Dictionary<string, string>(template.Parameters);
        if (parameters != null && template.Type == "check-cache-status")
        {
            parameters["cachedApps"] = "[" + string.Join(",", appIds.Select(id => $"{{\"appId\":\"{id}\",\"revision\":\"revision-0\"}}")) + "]";
        }
        return new CommandRequest { Id = template.Id, Type = template.Type, Parameters = parameters };
    }

    private static void AssertSignedOut(
        string caseName,
        CommandResponse reply,
        bool isLoggedIn,
        bool tokensExpired,
        int saves,
        List<string> failures)
    {
        if (reply.Success || !reply.RequiresLogin || reply.ErrorCode != "auth-lost" || isLoggedIn || !tokensExpired || saves != 1)
        {
            failures.Add($"{caseName}: success={reply.Success}, errorCode={reply.ErrorCode ?? "<null>"}, requiresLogin={reply.RequiresLogin}, isLoggedIn={isLoggedIn}, tokensExpired={tokensExpired}, saves={saves}");
        }
    }

    private static async Task<(CommandResponse Reply, bool IsLoggedIn, bool TokensExpired, int Saves)> RunAsync(
        IReadOnlyList<string> library,
        IReadOnlyDictionary<string, HttpStatusCode> packageStatuses,
        CommandRequest request)
    {
        string records = Path.Combine(Path.GetTempPath(), $"xbox-pkg-403-{Guid.NewGuid():N}.json");
        XboxAccountManager account = TopFallbackCountTests.CreateAccountManager();
        int saves = 0;
        TopFallbackCountTests.SetField(account, "_save", (Action)(() => saves++));
        using PackageStatusHandler shared = new PackageStatusHandler(library, packageStatuses);
        using CatalogHandler anonymous = new CatalogHandler(library, 1024);
        using HttpClientFactory clients = new HttpClientFactory(AnsiConsole.Console, account, shared, anonymous);
        XboxManager session = TopFallbackCountTests.CreateSession(clients, records);
        TopFallbackCountTests.SetField(session, "_accountManager", account);
        XboxPrefillApi api = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        TopFallbackCountTests.SetField(api, "_xboxManager", session);
        TopFallbackCountTests.SetField(api, "_isInitialized", true);
        TopFallbackCountTests.SetField(api, "_selectedAppsCache", library.ToList());
        PrefillProtocol protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        SocketCommandInterface commands = new SocketCommandInterface(0, protocol, (_, _) => Task.CompletedTask);
        TopFallbackCountTests.SetField(commands, "_api", api);
        try
        {
            CommandResponse reply = await commands.HandleCommandAsync(request, CancellationToken.None);
            CommandResponse statusReply = await commands.HandleCommandAsync(
                new CommandRequest { Id = "status", Type = "status" },
                CancellationToken.None);
            bool isLoggedIn = Assert.IsType<StatusData>(statusReply.Data).IsLoggedIn;
            return (reply, isLoggedIn, account.TokensAreExpired(), saves);
        }
        finally
        {
            TopFallbackCountTests.SetField(commands, "_api", null);
            await commands.DisposeAsync();
            File.Delete(records);
        }
    }

    private sealed class PackageStatusHandler(
        IReadOnlyList<string> library,
        IReadOnlyDictionary<string, HttpStatusCode> packageStatuses) : DelegatingHandler(new CatalogHandler(library, 1024))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("GetBasePackage", StringComparison.OrdinalIgnoreCase))
            {
                string contentId = uri.AbsolutePath.Split('/').Last();
                string appId = contentId.StartsWith("content-", StringComparison.OrdinalIgnoreCase)
                    ? contentId["content-".Length..]
                    : contentId;
                if (packageStatuses.TryGetValue(appId, out HttpStatusCode status))
                {
                    return Task.FromResult(new HttpResponseMessage(status));
                }
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}

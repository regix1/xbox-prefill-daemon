using System.Net;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

public sealed class ApiAuthAndTimeoutTests
{
    [Fact]
    public async Task ApiCallsPropagateXboxLoginExceptionInsteadOfReturningPartialResults()
    {
        List<string> failures = new List<string>();
        CatalogHandler catalog = new CatalogHandler(["OWNED"], 2097153);

        using CatalogOverrideHandler packageUnauthorized = new CatalogOverrideHandler(
            catalog,
            request => request.RequestUri!.Host == "packagespc.xboxlive.com"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : null);
        using HttpClientFactory packageClients = new HttpClientFactory(
            AnsiConsole.Console,
            SelectedAppsEstimateTests.CreateAccountManager(),
            packageUnauthorized,
            catalog);
        using XboxPrefillApi cdnApi = CreateApi(packageClients, ["OWNED"]);
        Exception? cdnEx = await Record.ExceptionAsync(() => cdnApi.GetCdnInfoAsync(["OWNED"]));
        if (cdnEx is not XboxLoginException)
        {
            failures.Add($"GetCdnInfoAsync returned {cdnEx?.GetType().Name ?? "success"} instead of XboxLoginException");
        }

        using XboxPrefillApi statusPackageApi = CreateApi(packageClients, ["OWNED"]);
        Exception? statusPackageEx = await Record.ExceptionAsync(() => statusPackageApi.GetSelectedAppsStatusAsync([]));
        if (statusPackageEx is not XboxLoginException)
        {
            failures.Add($"GetSelectedAppsStatusAsync (package 401) returned {statusPackageEx?.GetType().Name ?? "success"} instead of XboxLoginException");
        }

        using CatalogOverrideHandler titleHubUnauthorized = new CatalogOverrideHandler(
            catalog,
            request => request.RequestUri!.Host == "titlehub.xboxlive.com"
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : null);
        using HttpClientFactory titleHubClients = new HttpClientFactory(
            AnsiConsole.Console,
            SelectedAppsEstimateTests.CreateAccountManager(),
            titleHubUnauthorized,
            catalog);
        using XboxPrefillApi statusTitleHubApi = CreateApi(titleHubClients, ["OWNED"]);
        Exception? statusTitleHubEx = await Record.ExceptionAsync(() => statusTitleHubApi.GetSelectedAppsStatusAsync([]));
        if (statusTitleHubEx is not XboxLoginException)
        {
            failures.Add($"GetSelectedAppsStatusAsync (titlehub 401) returned {statusTitleHubEx?.GetType().Name ?? "success"} instead of XboxLoginException");
        }

        Assert.True(
            failures.Count == 0,
            "XboxPrefillApi swallowed XboxLoginException instead of passing it on: " + string.Join("; ", failures));
    }

    [Fact]
    public async Task RequestTimeoutOnOneGameDoesNotEndTheRunForLaterGames()
    {
        CatalogHandler baseCatalog = new CatalogHandler(["SLOW-CATALOG", "SLOW-PACKAGE", "GOOD"], 2097153);
        List<string> requestedProducts = new List<string>();
        using CatalogOverrideHandler anonymousHandler = new CatalogOverrideHandler(
            baseCatalog,
            request =>
            {
                if (request.RequestUri!.Query.Contains("bigIds=GOOD", StringComparison.Ordinal))
                {
                    lock (requestedProducts)
                    {
                        requestedProducts.Add("GOOD");
                    }
                }
                if (request.RequestUri.Query.Contains("bigIds=SLOW-CATALOG", StringComparison.Ordinal))
                {
                    throw new TaskCanceledException(
                        "The request was canceled due to the configured HttpClient.Timeout of 20 seconds elapsing.",
                        new TimeoutException());
                }
                return null;
            });
        using CatalogOverrideHandler sharedHandler = new CatalogOverrideHandler(
            baseCatalog,
            request =>
            {
                if (request.RequestUri!.AbsolutePath.Contains("content-SLOW-PACKAGE", StringComparison.Ordinal))
                {
                    throw new TaskCanceledException(
                        "The request was canceled due to the configured HttpClient.Timeout of 20 seconds elapsing.",
                        new TimeoutException());
                }
                return null;
            });
        using HttpClientFactory timeoutClients = new HttpClientFactory(
            AnsiConsole.Console,
            SelectedAppsEstimateTests.CreateAccountManager(),
            sharedHandler,
            anonymousHandler);
        using XboxPrefillApi timeoutApi = CreateApi(timeoutClients, []);
        using RequestBudget timeoutBudget = new RequestBudget(1);
        PrefillRun timeoutRun = new PrefillRun(
            "run-timeout",
            new PrefillProtocol(1),
            new RunOptions
            {
                AppIds = ["SLOW-CATALOG", "SLOW-PACKAGE", "GOOD"],
                MaxConcurrency = 1,
                CachedApps = [new CachedAppInput { AppId = "GOOD", Revision = "revision-1" }]
            },
            timeoutBudget,
            new ItemClaims(),
            NullProgress.Instance);

        Exception? timeoutOutcome = await Record.ExceptionAsync(
            () => timeoutApi.PrefillAsync(timeoutRun, CancellationToken.None));

        Assert.False(
            timeoutOutcome is OperationCanceledException,
            $"A per-game request timeout ended the run as a cancellation ({timeoutOutcome?.GetType().Name}) before GOOD was attempted.");
        lock (requestedProducts)
        {
            Assert.Contains("GOOD", requestedProducts);
        }

        IReadOnlyList<RunItemSnapshot> items = timeoutRun.Progress.GetPage().Items;
        Assert.Equal("failed", Assert.Single(items, item => item.AppId == "SLOW-CATALOG").Result);
        Assert.Equal("failed", Assert.Single(items, item => item.AppId == "SLOW-PACKAGE").Result);
        Assert.Equal("already_cached", Assert.Single(items, item => item.AppId == "GOOD").Result);

        using CancellationTokenSource callerCancel = new CancellationTokenSource();
        List<string> requestedAfterCancel = new List<string>();
        using CatalogOverrideHandler cancelAnonymous = new CatalogOverrideHandler(
            baseCatalog,
            request =>
            {
                if (request.RequestUri!.Query.Contains("bigIds=GOOD", StringComparison.Ordinal))
                {
                    lock (requestedAfterCancel)
                    {
                        requestedAfterCancel.Add("GOOD");
                    }
                }
                if (request.RequestUri.Query.Contains("bigIds=SLOW-CATALOG", StringComparison.Ordinal))
                {
                    callerCancel.Cancel();
                    throw new TaskCanceledException("Canceled by caller.", null, callerCancel.Token);
                }
                return null;
            });
        using HttpClientFactory cancelClients = new HttpClientFactory(
            AnsiConsole.Console,
            SelectedAppsEstimateTests.CreateAccountManager(),
            baseCatalog,
            cancelAnonymous);
        using XboxPrefillApi cancelApi = CreateApi(cancelClients, []);
        using RequestBudget cancelBudget = new RequestBudget(1);
        PrefillRun cancelRun = new PrefillRun(
            "run-cancel",
            new PrefillProtocol(1),
            new RunOptions
            {
                AppIds = ["SLOW-CATALOG", "GOOD"],
                MaxConcurrency = 1,
                CachedApps = [new CachedAppInput { AppId = "GOOD", Revision = "revision-1" }]
            },
            cancelBudget,
            new ItemClaims(),
            NullProgress.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelApi.PrefillAsync(cancelRun, callerCancel.Token));
        lock (requestedAfterCancel)
        {
            Assert.DoesNotContain("GOOD", requestedAfterCancel);
        }
    }

    internal static XboxPrefillApi CreateApi(HttpClientFactory clients, List<string> selectedApps)
    {
        XboxApi xboxApi = new XboxApi(AnsiConsole.Console, clients);
        XboxManager manager = (XboxManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
        SelectedAppsEstimateTests.SetField(manager, "_xboxApi", xboxApi);
        SelectedAppsEstimateTests.SetField(manager, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));
        SelectedAppsEstimateTests.SetField(manager, "_httpClientFactory", clients);
        SelectedAppsEstimateTests.SetField(manager, "_accountManager", clients.AccountManager);
        SelectedAppsEstimateTests.SetField(manager, "_authProvider", new LogoutClearsAccountTests.NeverCalledAuthProvider());
        SelectedAppsEstimateTests.SetField(manager, "_progress", NullProgress.Instance);
        SelectedAppsEstimateTests.SetField(manager, "_ansiConsole", AnsiConsole.Console);
        SelectedAppsEstimateTests.SetField(manager, "_downloadArgs", new DownloadArguments());
        SelectedAppsEstimateTests.SetField(manager, "_downloadHandler", new DownloadHandler(AnsiConsole.Console, NullProgress.Instance));
        SelectedAppsEstimateTests.SetField(manager, "_appInfoHandler", new AppInfoHandler(AnsiConsole.Console));

        XboxPrefillApi api = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        SelectedAppsEstimateTests.SetField(api, "_xboxManager", manager);
        SelectedAppsEstimateTests.SetField(api, "_isInitialized", true);
        SelectedAppsEstimateTests.SetField(api, "_selectedAppsCache", selectedApps);
        return api;
    }

    internal sealed class CatalogOverrideHandler(
        HttpMessageHandler inner,
        Func<HttpRequestMessage, HttpResponseMessage?> overrideResponse) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(inner, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage? response = overrideResponse(request);
            if (response != null)
            {
                return Task.FromResult(response);
            }
            return _invoker.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _invoker.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

using System.Net;
using System.Text.Json;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;

namespace XboxPrefill.Test;

/// <summary>
/// A bundle edition has no package of its own. Xbox answered for it, so it is not a game that could not be read.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class UnpackagedGameTests
{
    [Fact]
    public async Task AGameWithoutItsOwnPackageIsNotCountedAsFailed()
    {
        using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(),
            new CatalogHandler(["BUNDLE", "G2"], 1024), new BundleCatalogHandler());
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, []);

        CdnInfoResult paths = await api.GetCdnInfoAsync();

        Assert.Equal("G2", Assert.Single(paths.Apps).AppId);
        using JsonDocument reply = JsonDocument.Parse(
            JsonSerializer.Serialize(paths, DaemonSerializationContext.Default.CdnInfoResult));
        Assert.Equal(0, reply.RootElement.GetProperty("failedApps").GetInt32());
    }

    // A package that Xbox found and sent without any file is a read that failed, so its reason is not the bundle's.
    [Theory]
    [InlineData("BUNDLE", CacheReason.ManifestUnavailable)]
    [InlineData("EMPTY", CacheReason.InspectionFailed)]
    public async Task TheCacheCheckTellsAGameWithoutAPackageFromAnEmptyPackage(string appId, CacheReason reason)
    {
        // The package of EMPTY holds no file.
        using var packages = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(new CatalogHandler(["BUNDLE", "G2"], 1024),
            request => request.RequestUri!.AbsolutePath.EndsWith("/content-EMPTY", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"PackageFound":true,"PackageFiles":[]}""")
                }
                : null);
        using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(),
            packages, new BundleCatalogHandler());
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, []);

        CacheStatusResult result = await api.CheckCacheStatusAsync([new CachedAppInput { AppId = appId }], version: 2);

        AppCacheStatus app = Assert.Single(result.Apps);
        Assert.Equal(CacheOutcome.Unknown, app.Outcome);
        Assert.Equal(reason, app.Reason);
    }

    // The catalog of CatalogHandler, whose BUNDLE lists no package.
    private sealed class BundleCatalogHandler() : DelegatingHandler(new CatalogHandler(["BUNDLE", "G2"], 1024))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.Query.Contains("bigIds=BUNDLE", StringComparison.Ordinal))
            {
                return base.SendAsync(request, cancellationToken);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"Products":[{"ProductId":"BUNDLE","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[]}}}]}]}""")
            });
        }
    }
}

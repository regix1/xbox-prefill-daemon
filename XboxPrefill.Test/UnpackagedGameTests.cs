using System.Net;
using System.Text.Json;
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

using System.Text.Json;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// The size the panel shows for each selected game. A game whose size cannot be read must say so, since a bare 0 reads
/// as "nothing to download".
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class GameSizeReadTests
{
    [Theory]
    [InlineData("G1", "")]
    [InlineData("", "G1")]
    public async Task AGameWhoseSizeCannotBeReadSaysSoBesideOneThatIsSized(string forbidden, string unavailable)
    {
        using var packages = new ForbiddenGameTests.PackageStatusHandler(forbidden, unavailable);
        using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(),
            packages, new CatalogHandler(["G1", "G2"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["G1", "G2"]);

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync([]);

        // Read from the reply the manager gets, which decides from unavailableReasonCode.
        using JsonDocument reply = JsonDocument.Parse(
            JsonSerializer.Serialize(status, DaemonSerializationContext.Default.SelectedAppsStatus));
        IEnumerable<string> rows = reply.RootElement.GetProperty("apps").EnumerateArray().Select(app =>
            app.GetProperty("appId").GetString()
            + " " + app.GetProperty("downloadSize").GetInt64()
            + " " + (app.TryGetProperty("unavailableReasonCode", out JsonElement code) ? code.GetString() : "no reason"));
        Assert.Equal("G1 0 size-failed; G2 1024 no reason", string.Join("; ", rows));
        Assert.Equal(1024, status.TotalDownloadSize);
    }

    [Theory]
    [InlineData("Game [Preview]", true)]
    [InlineData("Game ] Two", false)]
    public async Task ATitleWithSquareBracketsIsSizedLikeAnyOther(string title, bool verboseLogs)
    {
        using var library = new TitledCatalogHandler(title);
        using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(),
            library, new CatalogHandler(["OWNED"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["OWNED"]);
        bool originalVerbose = AppConfig.VerboseLogs;
        AppConfig.VerboseLogs = verboseLogs;
        try
        {
            SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync([]);

            AppStatus app = Assert.Single(status.Apps);
            Assert.Equal(title, app.Name);
            Assert.Equal(1024, app.DownloadSize);
        }
        finally
        {
            AppConfig.VerboseLogs = originalVerbose;
        }
    }

    [Fact]
    public async Task TheDownloadPathAnswerCountsTheGamesItCouldNotRead()
    {
        var answers = new List<string>();
        foreach ((string forbidden, string unavailable) in new[] { ("G1", ""), ("", "G1"), ("", "") })
        {
            using var packages = new ForbiddenGameTests.PackageStatusHandler(forbidden, unavailable);
            using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(),
                packages, new CatalogHandler(["G1", "G2"], 1024));
            using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, []);

            CdnInfoResult paths = await api.GetCdnInfoAsync();

            // Read from the reply the manager gets, which decides from failedApps.
            using JsonDocument reply = JsonDocument.Parse(
                JsonSerializer.Serialize(paths, DaemonSerializationContext.Default.CdnInfoResult));
            IEnumerable<string?> games = reply.RootElement.GetProperty("apps").EnumerateArray()
                .Select(app => app.GetProperty("appId").GetString()).Order();
            int failed = reply.RootElement.TryGetProperty("failedApps", out JsonElement count) ? count.GetInt32() : 0;
            answers.Add($"{string.Join(",", games)} failed {failed}");
        }
        Assert.Equal(["G2 failed 1", "G2 failed 1", "G1,G2 failed 0"], answers);
    }

    // The library of CatalogHandler, whose one game carries the given title.
    private sealed class TitledCatalogHandler(string title) : DelegatingHandler(new CatalogHandler(["OWNED"], 1024))
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            string json = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Content = new StringContent(json.Replace("Game OWNED", title, StringComparison.Ordinal));
            return response;
        }
    }
}

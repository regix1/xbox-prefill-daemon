using System.Net;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A game can have several packages, and Microsoft updates each of them on its own. A finished prefill reports one
/// revision for the whole game, LANCache Manager stores it and sends it with the next prefill. So the revision has to
/// change with every package, and only then.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class GameWithSeveralPackagesTests : IDisposable
{
    // The length of the column in which LANCache Manager stores a revision.
    private const int LongestStoredRevision = 512;

    private readonly string _records = Path.Combine(Path.GetTempPath(), $"xbox-packages-{Guid.NewGuid():N}.json");
    private readonly bool _previousSkip = AppConfig.SkipDownloads;

    // The chunks go to the cache at port 80, which a test cannot serve; the run finishes its games all the same.
    public GameWithSeveralPackagesTests() => AppConfig.SkipDownloads = true;

    public void Dispose()
    {
        AppConfig.SkipDownloads = _previousSkip;
        File.Delete(_records);
    }

    // Each list names the packages in the order of the catalog, with their versions.
    [Theory]
    [InlineData("first=1,second=1", "first=1,second=2", "completed")]
    [InlineData("first=1,second=2", "first=1,second=3", "completed")]
    [InlineData("first=1,second=2", "first=2,second=2", "completed")]
    [InlineData("first=1,second=2", "first=2,second=1", "completed")]
    [InlineData("first=1,second=2,third=3", "first=1,second=2,third=4", "completed")]
    [InlineData("first=1,second=1", "first=1,second=1", "already_cached")]
    [InlineData("first=1,second=2", "first=1,second=2", "already_cached")]
    [InlineData("first=1,second=2", "second=2,first=1", "already_cached")]
    public async Task AnUpdateOfAnyPackageIsDownloadedAsync(string before, string after, string result)
    {
        RunItemSnapshot first = await PrefillAsync(before, null);
        Assert.Equal("completed", first.Result);

        RunItemSnapshot second = await PrefillAsync(after, first.CacheRevision);

        Assert.True(second.Result == result,
            $"the packages went from {before} to {after}, and the prefill ended as {second.Result} instead of {result}");
    }

    [Fact]
    public async Task TheRevisionOfAGameWithManyPackagesFitsInTheManagersRecordAsync()
    {
        string[] packages = Enumerable.Range(1, 40)
            .Select(number => $"00000000-0000-0000-0000-{number:D12}=10.0.{number}.0").ToArray();
        string before = string.Join(",", packages);
        string lastUpdated = string.Join(",", packages[..^1].Append("00000000-0000-0000-0000-000000000040=10.0.41.0"));

        string revision = Assert.IsType<string>((await PrefillAsync(before, null)).CacheRevision);

        Assert.True(revision.Length <= LongestStoredRevision, $"the revision has {revision.Length} characters");
        Assert.Equal("already_cached", (await PrefillAsync(before, revision)).Result);
        string? updated = (await PrefillAsync(lastUpdated, revision)).Result;
        Assert.True(updated == "completed", $"the last of 40 packages was updated, and the prefill ended as {updated}");
    }

    // Prefills the game as LANCache Manager asks for it, with the revision of its record when it has one.
    private async Task<RunItemSnapshot> PrefillAsync(string packages, string? revision)
    {
        string[][] versions = packages.Split(',').Select(package => package.Split('=')).ToArray();
        using var xbox = new CatalogHandler(["G1"], 1024);
        using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(),
            new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, request => Answer(request, "G1", versions)),
            new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, request => Answer(request, "G1", versions)));
        XboxManager session = TopFallbackCountTests.CreateSession(clients, _records);
        using var budget = new RequestBudget(1);
        var run = new PrefillRun("run", new PrefillProtocol(1), new RunOptions
        {
            AppIds = ["G1"],
            MaxConcurrency = 1,
            CachedApps = revision == null ? [] : [new CachedAppInput { AppId = "G1", Revision = revision }]
        }, budget, new ItemClaims(), NullProgress.Instance);

        await session.DownloadMultipleAppsAsync(run, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        return Assert.Single(run.Progress.GetPage().Items);
    }

    // The catalog's list of a game's packages and each package with one file. The handler behind it answers the rest.
    internal static HttpResponseMessage? Answer(HttpRequestMessage request, string productId, string[][] versions)
    {
        Uri uri = request.RequestUri!;
        string? json = null;
        if (uri.Query.Contains("bigIds=" + productId, StringComparison.Ordinal))
        {
            string names = string.Join(",", versions.Select(package => $$"""{"ContentId":"{{package[0]}}"}"""));
            json = $$"""{"Products":[{"ProductId":"{{productId}}","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[""" + names + "]}}}]}]}";
        }
        else if (versions.FirstOrDefault(package => uri.AbsolutePath.EndsWith("/" + package[0], StringComparison.Ordinal)) is [string id, string version])
        {
            json = $$"""{"PackageFound":true,"ContentId":"{{id}}","Version":"{{version}}","PackageFiles":[{"FileName":"file.bin","FileSize":1024,"RelativeUrl":"/files/{{id}}","CdnRootPaths":["https://assets1.xboxlive.com"]}]}""";
        }
        return json == null ? null : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    }
}

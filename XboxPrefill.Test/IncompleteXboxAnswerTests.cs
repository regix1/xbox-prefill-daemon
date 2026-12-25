using System.Net;
using System.Reflection;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Xbox can answer with success and leave out a part the run needs: a package's file list, a file's name or address, or
/// the list of the account's games. The run must not count what it could not see as done.
/// </summary>
public sealed class IncompleteXboxAnswerTests
{
    private const string WholeFile = """{"FileName":"file.bin","FileSize":1024,"RelativeUrl":"/files/2","CdnRootPaths":["https://assets1.xboxlive.com"]}""";

    // The game has two packages. The first one is whole and in the cache; the second one answers as given.
    [Theory]
    [InlineData("""{"PackageFound":true,"Version":"revision-1"}""", "failed")]
    [InlineData("""{"PackageFound":true,"Version":"revision-1","PackageFiles":[]}""", "already_cached")]
    [InlineData("""{"PackageFound":true,"Version":"revision-1","PackageFiles":[{"FileSize":1024,"RelativeUrl":"/files/2","CdnRootPaths":["https://assets1.xboxlive.com"]}]}""", "failed")]
    [InlineData("""{"PackageFound":true,"Version":"revision-1","PackageFiles":[{"FileName":"file.bin","FileSize":1024,"CdnRootPaths":["https://assets1.xboxlive.com"]}]}""", "failed")]
    [InlineData("""{"PackageFound":true,"Version":"revision-1","PackageFiles":[{"FileName":"file.bin","FileSize":1024,"RelativeUrl":"/files/2","CdnRootPaths":[]}]}""", "failed")]
    [InlineData("""{"PackageFound":true,"Version":"revision-1","PackageFiles":[{"FileName":"file.bin","FileSize":1024,"RelativeUrl":"/files/2"}]}""", "failed")]
    [InlineData("""{"PackageFound":false}""", "already_cached")]
    [InlineData("""{"PackageFound":true,"Version":"revision-1","PackageFiles":[""" + WholeFile + """,{"FileName":"file.phf"},{"FileName":"file.xsp"}]}""", "already_cached")]
    public async Task AGameCountsAsDoneOnlyWhenEveryPackageNamesItsFiles(string secondPackage, string result)
    {
        OperationPage ended = await RunAsync("""{"titles":[]}""", secondPackage, start => start.Parameters!["appIds"] = "[\"G1\"]");

        Assert.Equal(result, Assert.Single(ended.Items).Result);
        Assert.Equal(result == "failed" ? "failed" : "completed", ended.Operation.State);
    }

    // An account without games gets an empty list.
    [Theory]
    [InlineData("""{"xuid":"test-xuid"}""", "failed", "download-failed")]
    [InlineData("null", "failed", "download-failed")]
    [InlineData("""{"titles":[]}""", "completed", null)]
    public async Task ARunOfTheWholeLibraryNeedsTheListOfGames(string titles, string state, string? reason)
    {
        OperationPage ended = await RunAsync(titles, """{"PackageFound":false}""", start =>
        {
            start.Parameters!.Remove("appIds");
            start.Parameters["selection"] = "all";
        });

        Assert.Equal(state, ended.Operation.State);
        Assert.Equal(reason, ended.Operation.Reason);
    }

    private static async Task<OperationPage> RunAsync(string titles, string secondPackage, Action<CommandRequest> select)
    {
        var protocol = new PrefillProtocol(AppConfig.MaxConcurrentRequests);
        string records = Path.Combine(Path.GetTempPath(), $"xbox-incomplete-{Guid.NewGuid():N}.json");
        using var clients = new HttpClientFactory(AnsiConsole.Console, TopFallbackCountTests.CreateAccountManager(),
            new AnswerHandler(titles, secondPackage), new AnswerHandler(titles, secondPackage));
        XboxManager session = TopFallbackCountTests.CreateSession(clients, records);
        await using var commands = new SocketCommandInterface(0, protocol, session.DownloadMultipleAppsAsync);
        try
        {
            CommandRequest start = ConcurrentPrefillTests.Start("run", protocol);
            start.Parameters!["cachedApps"] = """[{"appId":"G1","revision":"revision-1"}]""";
            select(start);
            CommandResponse started = await commands.HandleCommandAsync(start, CancellationToken.None);
            Assert.True(started.Success, started.Error);
            OwnedOperationCoordinator owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
                .GetField("_prefillOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(commands)!;
            await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);
            return owner.GetOperation("run", 0, 100)!;
        }
        finally
        {
            File.Delete(records);
        }
    }

    // The answers of CatalogHandler, except the account's games, the two packages of G1 and the second one's content.
    private sealed class AnswerHandler(string titles, string secondPackage) : DelegatingHandler(new CatalogHandler(["G1"], 1024))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            string? json = uri.AbsolutePath.Contains("titlehistory", StringComparison.OrdinalIgnoreCase) ? titles
                : uri.Query.Contains("bigIds=", StringComparison.Ordinal)
                    ? """{"Products":[{"ProductId":"G1","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[{"ContentId":"content-1"},{"ContentId":"content-2"}]}}}]}]}"""
                : uri.AbsolutePath.EndsWith("/content-2", StringComparison.Ordinal) ? secondPackage
                : null;
            return json == null
                ? base.SendAsync(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}

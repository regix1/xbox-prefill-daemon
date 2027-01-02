using System.Net;
using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

/// <summary>
/// A firewall, a proxy or Microsoft's own network edge can answer a request with 403 and a page of its own. That says
/// nothing about the account: the saved login stays, and only the command or the run that met the page fails. A 403 with
/// an error of Xbox Live itself still ends the sign-in.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class BlockPageKeepsTheLoginTests : IDisposable
{
    private const string Library = "titlehub.xboxlive.com";
    private const string Packages = "packagespc.xboxlive.com";
    private const string BlockPage = "<html><body>Access denied</body></html>";

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();

    public void Dispose()
    {
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    [Theory]
    [InlineData(Library, BlockPage)]
    [InlineData(Library, """{"code":403,"message":"Access denied"}""")]
    [InlineData(Library, "\"Access denied\"")]
    [InlineData(Library, "")]
    [InlineData(Packages, BlockPage)]
    [InlineData(Packages, """{"code":403,"message":"Access denied"}""")]
    [InlineData(Packages, "\"Access denied\"")]
    [InlineData(Packages, "")]
    public async Task ABlockPageFailsOneRequestAndKeepsTheDaemonSignedInAsync(string host, string body)
    {
        var commands = new List<string> { "get-cdn-info", "get-selected-apps-status", "check-cache-status", RefusalOfARenewedTokenTests.Game };
        if (host == Library) { commands.Add("get-owned-games"); }

        var wrong = new List<string>();
        foreach (string command in commands)
        {
            using var xbox = new SharedLoginFolderTests.XboxAccounts();
            string? page = body;
            int blocked = 0;
            using var edge = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, request =>
            {
                if (page == null || request.RequestUri!.Host != host) { return null; }
                blocked++;
                return Forbidden(page);
            });
            await using ConnectedDaemon daemon = await RefusalOfARenewedTokenTests.StartAsync(xbox.SignedInAccount(), edge);

            string ended = await RefusalOfARenewedTokenTests.EndingAsync(daemon, command).WaitAsync(ConnectedDaemon.Limit);

            if (blocked == 0) { wrong.Add($"{command}: met no block page"); }
            wrong.AddRange((await RefusalOfARenewedTokenTests.LossesAsync(daemon, ended)).Select(loss => $"{command}: {loss}"));
            if (command == RefusalOfARenewedTokenTests.Game && !ended.Contains("\"download-failed\"", StringComparison.Ordinal))
            {
                wrong.Add($"the run ended as {ended}");
            }

            // Without the block the saved login goes on, and nobody has to sign in.
            page = null;
            JsonElement next = await daemon.SendAsync("get-cdn-info").WaitAsync(ConnectedDaemon.Limit);
            if (!ConnectedDaemon.Flag(next, "success") || next.GetProperty("data").GetProperty("apps").GetArrayLength() != 1)
            {
                wrong.Add($"{command}: after the block a read answers {next.GetRawText()}");
            }
            XboxAccount stored = SharedLoginFolderTests.SavedAccount()!;
            if (stored.XboxLiveToken != SharedLoginFolderTests.XboxAccounts.TitleAccess("o.1.1")
                || stored.UpdateToken != SharedLoginFolderTests.XboxAccounts.UpdateAccess("o.1.1"))
            {
                wrong.Add($"{command}: the good access tokens are gone from the file");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // The page never arrives whole. The daemon waits 20 seconds for a body, which is longer than the usual limit here.
    [Theory]
    [InlineData(Library, "get-owned-games")]
    [InlineData(Packages, "get-cdn-info")]
    public async Task ABlockPageThatStopsKeepsTheDaemonSignedInAsync(string host, string command)
    {
        using var edge = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(_xbox, request => request.RequestUri!.Host == host
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StreamContent(new XboxApiCancellationTests.BlockingReadStream()) }
            : null);
        await using ConnectedDaemon daemon = await RefusalOfARenewedTokenTests.StartAsync(_xbox.SignedInAccount(), edge);

        string ended = await RefusalOfARenewedTokenTests.EndingAsync(daemon, command).WaitAsync(TimeSpan.FromSeconds(40));

        Assert.Empty(await RefusalOfARenewedTokenTests.LossesAsync(daemon, ended));
        if (host == Library) { Assert.Contains("403", ended, StringComparison.Ordinal); }
    }

    // Each game could hold up the command for 20 seconds. After the first page no later answer can sign the daemon out.
    [Fact]
    public async Task OnlyTheFirstOfTwoBlockPagesThatStopIsWaitedForAsync()
    {
        using var first = new XboxApiCancellationTests.BlockingReadStream();
        using var second = new XboxApiCancellationTests.BlockingReadStream();
        using var edge = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(_xbox, request => request.RequestUri!.Host != Packages ? null
            : new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StreamContent(request.RequestUri.AbsolutePath.EndsWith("content-G1", StringComparison.Ordinal) ? first : second)
            });
        await using ConnectedDaemon daemon = await RefusalOfARenewedTokenTests.StartAsync(_xbox.SignedInAccount(), edge);

        JsonElement answer = await ReadTwoGamesAsync(daemon, TimeSpan.FromSeconds(60));

        Assert.Empty(await RefusalOfARenewedTokenTests.LossesAsync(daemon, answer.GetRawText()));
        Assert.Equal(2, answer.GetProperty("data").GetProperty("failedApps").GetInt32());
        Assert.True(first.ReadStarted.IsCompleted, "the first page was not read");
        Assert.False(second.ReadStarted.IsCompleted, "the second page was waited for too");
    }

    // The connection breaks in the middle of the page. Nothing was written, so a run must not say that a write failed.
    [Theory]
    [InlineData(Library, "get-owned-games", "403")]
    [InlineData(Library, RefusalOfARenewedTokenTests.Game, "\"download-failed\"")]
    [InlineData(Packages, RefusalOfARenewedTokenTests.Game, "\"download-failed\"")]
    public async Task ABlockPageThatBreaksOffKeepsTheDaemonSignedInAsync(string host, string command, string named)
    {
        using var edge = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(_xbox, request => request.RequestUri!.Host == host
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StreamContent(new BrokenBody()) }
            : null);
        await using ConnectedDaemon daemon = await RefusalOfARenewedTokenTests.StartAsync(_xbox.SignedInAccount(), edge);

        string ended = await RefusalOfARenewedTokenTests.EndingAsync(daemon, command).WaitAsync(ConnectedDaemon.Limit);

        Assert.Empty(await RefusalOfARenewedTokenTests.LossesAsync(daemon, ended));
        Assert.Contains(named, ended, StringComparison.Ordinal);
    }

    // Of two games one is refused by Xbox Live and the other one meets a block page, so nobody knows whether the sign-in is good.
    [Theory]
    [InlineData("content-G1")]
    [InlineData("content-G2")]
    public async Task ABlockPageBesideARefusedGameKeepsTheDaemonSignedInAsync(string refused)
    {
        using var edge = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(_xbox, request => request.RequestUri!.Host != Packages ? null
            : request.RequestUri.AbsolutePath.EndsWith(refused, StringComparison.Ordinal)
                ? SharedLoginFolderTests.XboxAccounts.Refusal(HttpStatusCode.Forbidden)
                : Forbidden(BlockPage));
        await using ConnectedDaemon daemon = await RefusalOfARenewedTokenTests.StartAsync(_xbox.SignedInAccount(), edge);

        JsonElement answer = await ReadTwoGamesAsync(daemon, ConnectedDaemon.Limit);

        Assert.Empty(await RefusalOfARenewedTokenTests.LossesAsync(daemon, answer.GetRawText()));
        Assert.Equal(2, answer.GetProperty("data").GetProperty("failedApps").GetInt32());
    }

    // Passes with the released daemon too. Microsoft documents both bodies for Xbox Live, and that the errorCode can be null.
    [Theory]
    [InlineData(Library, """{"errorCode":8377,"errorMessage":"XUID specified in the claim does not match URI XUID."}""")]
    [InlineData(Library, """{"errorCode":null,"errorMessage":"Forbidden"}""")]
    [InlineData(Library, """{"code":4000,"source":"ReputationFD","description":"Forbidden"}""")]
    [InlineData(Packages, """{"errorCode":8377,"errorMessage":"XUID specified in the claim does not match URI XUID."}""")]
    [InlineData(Packages, """{"errorCode":null,"errorMessage":"Forbidden"}""")]
    [InlineData(Packages, """{"code":4000,"source":"ReputationFD","description":"Forbidden"}""")]
    public async Task AnXboxErrorSignsTheDaemonOutAsync(string host, string body)
    {
        using var edge = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(_xbox, request => request.RequestUri!.Host == host ? Forbidden(body) : null);
        await using ConnectedDaemon daemon = await RefusalOfARenewedTokenTests.StartAsync(_xbox.SignedInAccount(), edge);

        string ended = await RefusalOfARenewedTokenTests.EndingAsync(daemon, RefusalOfARenewedTokenTests.Game).WaitAsync(ConnectedDaemon.Limit);

        Assert.Contains("\"auth-lost\"", ended, StringComparison.Ordinal);
        await daemon.WaitForStateAsync("auth-required");
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("works") == null);
    }

    // Passes with the released daemon too: no service of the sign-in refuses an account with a 403.
    [Theory]
    [InlineData("login.live.com", "o.1.1")]
    [InlineData("user.auth.xboxlive.com", "o.1.2")]
    [InlineData("device.auth.xboxlive.com", "o.1.2")]
    [InlineData("xsts.auth.xboxlive.com", "o.1.2")]
    public async Task ABlockPageDuringARenewalKeepsTheDaemonSignedInAsync(string host, string savedMeanwhile)
    {
        string? page = BlockPage;
        using var edge = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(_xbox, request => page != null && request.RequestUri!.Host == host ? Forbidden(page) : null);
        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        await using ConnectedDaemon daemon = await RefusalOfARenewedTokenTests.StartAsync(SharedLoginFolderTests.LoadWith(edge), edge);

        string ended = await RefusalOfARenewedTokenTests.EndingAsync(daemon, "get-owned-games").WaitAsync(ConnectedDaemon.Limit);

        Assert.Contains("403", ended, StringComparison.Ordinal);
        Assert.Empty(await RefusalOfARenewedTokenTests.LossesAsync(daemon, ended));
        Assert.Equal(savedMeanwhile, SharedLoginFolderTests.SavedRefreshToken());

        page = null;
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit));
    }

    private static HttpResponseMessage Forbidden(string body) => new(HttpStatusCode.Forbidden) { Content = new StringContent(body) };

    // Reads the packages of G1 and then of G2.
    private static Task<JsonElement> ReadTwoGamesAsync(ConnectedDaemon daemon, TimeSpan limit)
        => daemon.SendAsync(new CommandRequest
        {
            Type = "get-cdn-info",
            Parameters = new() { ["appIds"] = """["G1","G2"]""" }
        }).WaitAsync(limit);

    private sealed class BrokenBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
    }
}

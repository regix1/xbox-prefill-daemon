using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

public sealed class LoginCancelTests
{
    [Fact]
    public async Task CanceledDeviceCodeLoginEndsAndFreesTheAccount()
    {
        using var http = new PendingDeviceCodeHandler();
        var presented = new PresentRecorder();
        var account = new XboxAccountManager(AnsiConsole.Console, presented, http, () => { });
        var manager = (XboxManager)RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
        typeof(XboxManager).GetField("_accountManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, account);
        using var cancellation = new CancellationTokenSource();

        var login = manager.InitializeAsync(cancellation.Token);
        await presented.Presented.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        // cancel-login answers only after ClearAccount gets the account lock the login holds.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(TimeSpan.FromSeconds(10)));
        await Task.Run(account.ClearAccount).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OneTimedOutPollKeepsTheSignInPolling()
    {
        // A handler that throws a cancel exception with no caller cancel is what HttpClient reports for a timed-out request.
        using var http = new TokenPollHandler(
            () => throw new TaskCanceledException(),
            () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"access_denied\"}") });
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Contains("access_denied", error.Message);
        Assert.Equal(2, http.TokenPosts);
    }

    [Fact]
    public async Task OneServerErrorKeepsTheSignInPolling()
    {
        using var http = new TokenPollHandler(
            () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("<html>Service Unavailable</html>", Encoding.UTF8, "text/html")
            },
            () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"access_denied\"}") });
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Contains("access_denied", error.Message);
        Assert.Equal(2, http.TokenPosts);
    }

    [Fact]
    public async Task ANonJsonClientErrorCountsAsAFailedPoll()
    {
        using var http = new TokenPollHandler(
            () => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("<html>bad gateway</html>", Encoding.UTF8, "text/html")
            },
            () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"access_denied\"}") });
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Contains("access_denied", error.Message);
        Assert.Equal(2, http.TokenPosts);
    }

    [Fact]
    public async Task ThreeNonJsonClientErrorsEndTheSignInNamingTheStatus()
    {
        static HttpResponseMessage ErrorPage() => new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("<html>bad gateway</html>", Encoding.UTF8, "text/html")
        };
        using var http = new TokenPollHandler(ErrorPage, ErrorPage, ErrorPage);
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("400", error.Message);
        Assert.Equal(3, http.TokenPosts);
    }

    [Fact]
    public async Task OneDroppedConnectionKeepsTheSignInPolling()
    {
        using var http = new TokenPollHandler(
            () => throw new HttpRequestException("connection reset"),
            () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"access_denied\"}") });
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Contains("access_denied", error.Message);
        Assert.Equal(2, http.TokenPosts);
    }

    [Fact]
    public async Task ServerErrorFromTheTokenEndpointNamesTheStatus()
    {
        static HttpResponseMessage Unavailable() => new(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("<html>Service Unavailable</html>", Encoding.UTF8, "text/html")
        };
        using var http = new TokenPollHandler(Unavailable, Unavailable, Unavailable);
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("503", error.Message);
        Assert.Equal(3, http.TokenPosts);
    }

    [Fact]
    public async Task OneHtmlPageWithStatus200KeepsPollingFiveSecondsLaterAsync()
    {
        using var http = new TokenPollHandler(
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>Temporarily unavailable</html>", Encoding.UTF8, "text/html")
            },
            () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"access_denied\"}") });
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        XboxLoginException error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Contains("access_denied", error.Message);
        Assert.Equal(2, http.TokenPosts);
        TimeSpan gap = http.TokenPostTimes[1] - http.TokenPostTimes[0];
        Assert.True(gap >= TimeSpan.FromSeconds(5.2), $"Expected at least 5.2s between poll 1 and poll 2, got {gap.TotalSeconds:F2}s.");
    }

    [Fact]
    public async Task ThreeHtmlPagesWithStatus200EndTheSignInWithErrorAsync()
    {
        static HttpResponseMessage HtmlPage() => new(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>Temporarily unavailable</html>", Encoding.UTF8, "text/html")
        };
        using var http = new TokenPollHandler(HtmlPage, HtmlPage, HtmlPage);
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        await Assert.ThrowsAsync<JsonException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(3, http.TokenPosts);
        TimeSpan firstGap = http.TokenPostTimes[1] - http.TokenPostTimes[0];
        TimeSpan secondGap = http.TokenPostTimes[2] - http.TokenPostTimes[1];
        Assert.True(firstGap >= TimeSpan.FromSeconds(5.2), $"Expected at least 5.2s between poll 1 and poll 2, got {firstGap.TotalSeconds:F2}s.");
        Assert.True(secondGap >= TimeSpan.FromSeconds(10.2), $"Expected at least 10.2s between poll 2 and poll 3, got {secondGap.TotalSeconds:F2}s.");
    }

    [Fact]
    public async Task SlowDownAddsFiveSecondsOnlyOnceAsync()
    {
        using var http = new TokenPollHandler(
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"error\":\"slow_down\"}")
            },
            () => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"access_denied\"}") });
        var account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => { });

        XboxLoginException error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.Contains("access_denied", error.Message);
        Assert.Equal(2, http.TokenPosts);
        TimeSpan gap = http.TokenPostTimes[1] - http.TokenPostTimes[0];
        Assert.True(gap >= TimeSpan.FromSeconds(5.2) && gap < TimeSpan.FromSeconds(9.5),
            $"Expected slow_down to add 5s once (between 5.2s and 9.5s), got {gap.TotalSeconds:F2}s.");
    }

    [Fact]
    public async Task CancelAfterAnOlderSignInFailedStillCancels()
    {
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), execute: null);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(SocketCommandInterface).GetField("_isLoggingIn", flags)!.SetValue(commands, true);
        typeof(SocketCommandInterface).GetField("_loginGeneration", flags)!.SetValue(commands, 5L);
        typeof(SocketCommandInterface).GetField("_failedLoginGeneration", flags)!.SetValue(commands, 4L);

        var response = await commands.HandleCommandAsync(
            new CommandRequest { Id = "cancel-login", Type = "cancel-login" },
            CancellationToken.None);

        Assert.Equal("Login canceled", response.Message);
    }

    [Theory]
    [InlineData(true, "new-refresh-token")]
    [InlineData(false, null)]
    public async Task ACancelAfterTheRefreshKeepsTheNewRefreshToken(bool hasSavedLogin, string? expected)
    {
        using var cancellation = new CancellationTokenSource();
        using var http = new CancelAfterTheTokenHandler(cancellation);
        string? stored = null;
        XboxAccountManager? account = null;
        account = new XboxAccountManager(AnsiConsole.Console, new PresentRecorder(), http, () => stored = account!.Account.RefreshToken);
        if (hasSavedLogin)
        {
            using XblRequestSigner signer = XblRequestSigner.CreateNew();
            typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(account,
                new XboxAccount { RefreshToken = "old-refresh-token", DeviceKeyPkcs8 = signer.ExportPkcs8Base64() });
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => account.LoginAsync(cancellationToken: cancellation.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(expected, stored);
    }

    [Fact]
    public async Task ACancelWhileMicrosoftAnswersTheRenewalKeepsTheNewRefreshToken()
    {
        using var http = new AccountRefreshTests.LoginHandler();
        using var cancellation = new CancellationTokenSource();
        string? stored = null;
        XboxAccountManager account = SavedAccount(http, new PresentRecorder(), token => stored = token);

        Task login = account.LoginAsync(cancellationToken: cancellation.Token);
        await http.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        http.Release.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("test-refresh", stored);
        Assert.Equal("test-refresh", account.Account.RefreshToken);
    }

    [Fact]
    public async Task ACanceledRenewalWithoutAnAnswerEndsWithinFiveSecondsAndFreesTheAccount()
    {
        using var http = new AccountRefreshTests.LoginHandler();
        using var cancellation = new CancellationTokenSource();
        string? stored = null;
        XboxAccountManager account = SavedAccount(http, new PresentRecorder(), token => stored = token);

        Task login = account.LoginAsync(cancellationToken: cancellation.Token);
        await http.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        // Five seconds, and a slow machine on top. cancel-login answers only after ClearAccount gets the account lock.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(TimeSpan.FromSeconds(7)));
        await Task.Run(account.ClearAccount).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Null(stored);
    }

    [Fact]
    public async Task ACancelOfTheCodeAfterARefusedAccountKeepsTheRenewedRefreshToken()
    {
        using var http = new RefusingXboxHandler(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"authorization_pending\"}")
        });
        using var cancellation = new CancellationTokenSource();
        var presented = new PresentRecorder();
        string? stored = null;
        XboxAccountManager account = SavedAccount(http, presented, token => stored = token);

        Task login = account.LoginAsync(cancellationToken: cancellation.Token);
        await presented.Presented.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("renewed-refresh-token", stored);
    }

    [Fact]
    public async Task ACodeForAnAccountThatIsRefusedTooNamesTheReasonAndIsNotStored()
    {
        using var http = new RefusingXboxHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"access_token\":\"code-access\",\"refresh_token\":\"code-refresh-token\"}")
        });
        string? stored = null;
        XboxAccountManager account = SavedAccount(http, new PresentRecorder(), token => stored = token);

        XboxLoginException refused = await Assert.ThrowsAsync<XboxLoginException>(
            () => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains("banned", refused.Message, StringComparison.Ordinal);
        Assert.Equal("renewed-refresh-token", stored);
    }

    private static XboxAccountManager SavedAccount(HttpMessageHandler http, PresentRecorder presented, Action<string?> onSave)
    {
        XboxAccountManager? account = null;
        account = new XboxAccountManager(AnsiConsole.Console, presented, http, () => onSave(account!.Account.RefreshToken));
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(account,
            new XboxAccount { RefreshToken = "old-refresh-token", DeviceKeyPkcs8 = signer.ExportPkcs8Base64() });
        return account;
    }

    // Microsoft renews the saved sign-in and hands out a code, but Xbox refuses every account.
    private sealed class RefusingXboxHandler(HttpResponseMessage codeReply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "login.live.com")
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"XErr\":2148916227}") };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"device_code\":\"test-device\",\"user_code\":\"TESTCODE\",\"verification_uri\":\"https://www.microsoft.com/link\",\"interval\":1,\"expires_in\":900}")
                };
            }
            string form = await request.Content!.ReadAsStringAsync(cancellationToken);
            return form.Contains("device_code=", StringComparison.Ordinal)
                ? codeReply
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"access_token\":\"renewed-access\",\"refresh_token\":\"renewed-refresh-token\"}")
                };
        }
    }

    // Microsoft hands out a token, then the person cancels while the Xbox tokens are being requested.
    private sealed class CancelAfterTheTokenHandler(CancellationTokenSource cancellation) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "login.live.com")
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            string json = request.RequestUri.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal)
                ? "{\"device_code\":\"test-device\",\"user_code\":\"TESTCODE\",\"verification_uri\":\"https://www.microsoft.com/link\",\"interval\":1,\"expires_in\":900}"
                : "{\"access_token\":\"test-access\",\"refresh_token\":\"new-refresh-token\"}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    internal sealed class PresentRecorder : IXboxAuthProvider
    {
        public TaskCompletionSource Presented { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, string? reasonCode, CancellationToken cancellationToken = default)
        {
            Presented.TrySetResult();
            return Task.CompletedTask;
        }

        public void CancelPendingRequest() { }
    }

    // Issues a device code, then reports the code as not yet entered on every poll.
    private sealed class PendingDeviceCodeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.RequestUri!.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal)
                ? "{\"device_code\":\"test-device\",\"user_code\":\"TESTCODE\",\"verification_uri\":\"https://www.microsoft.com/link\",\"interval\":1,\"expires_in\":900}"
                : "{\"error\":\"authorization_pending\"}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    // Issues a device code, then answers each token poll with the next reply in order; a reply may throw.
    private sealed class TokenPollHandler : HttpMessageHandler
    {
        private readonly Func<HttpResponseMessage>[] _tokenReplies;
        private readonly long _startTimestamp = Stopwatch.GetTimestamp();

        public TokenPollHandler(params Func<HttpResponseMessage>[] tokenReplies) => _tokenReplies = tokenReplies;

        public int TokenPosts { get; private set; }

        public List<TimeSpan> TokenPostTimes { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal))
            {
                const string json = "{\"device_code\":\"test-device\",\"user_code\":\"TESTCODE\",\"verification_uri\":\"https://www.microsoft.com/link\",\"interval\":1,\"expires_in\":900}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }

            TokenPostTimes.Add(Stopwatch.GetElapsedTime(_startTimestamp));
            return Task.FromResult(_tokenReplies[TokenPosts++]());
        }
    }
}

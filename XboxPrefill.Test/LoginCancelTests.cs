using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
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

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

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

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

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

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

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

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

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

        var error = await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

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

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Contains("503", error.Message);
        Assert.Equal(3, http.TokenPosts);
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

    private sealed class PresentRecorder : IXboxAuthProvider
    {
        public TaskCompletionSource Presented { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PresentDeviceCodeAsync(string userCode, string verificationUri, CancellationToken cancellationToken = default)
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

        public TokenPollHandler(params Func<HttpResponseMessage>[] tokenReplies) => _tokenReplies = tokenReplies;

        public int TokenPosts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal))
            {
                const string json = "{\"device_code\":\"test-device\",\"user_code\":\"TESTCODE\",\"verification_uri\":\"https://www.microsoft.com/link\",\"interval\":1,\"expires_in\":900}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }

            return Task.FromResult(_tokenReplies[TokenPosts++]());
        }
    }
}

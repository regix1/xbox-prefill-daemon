using System.Text.Json;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

/// <summary>
/// The manager hands over the login of another account, and the sign-in ends before it is complete. Microsoft has replaced
/// the refresh token by then. A stop of the daemon keeps the new one, and nothing of the earlier account beside it. A
/// person's cancel keeps the earlier login.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class HandedOverLoginEndsTests : IDisposable
{
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();

    public void Dispose()
    {
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // The stop comes with the answer of Microsoft, or with one of the requests for the Xbox tokens after it.
    [Theory]
    [InlineData("login.live.com")]
    [InlineData("user.auth.xboxlive.com")]
    [InlineData("device.auth.xboxlive.com")]
    [InlineData("xsts.auth.xboxlive.com")]
    public async Task AStopKeepsTheNewLoginWithoutAnythingOfTheEarlierAccountAsync(string service)
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        string earlierKey = account.Account.DeviceKeyPkcs8;
        using var stop = new CancellationTokenSource();
        using CancellationTokenSource signIn = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        using var microsoft = new EndsAt(_xbox, service, stop.Cancel);
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(microsoft, disposeHandler: false));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => account.ImportAndLoginAsync(_xbox.Handover("n"), "", signIn.Token, stop.Token));

        XboxAccount saved = SharedLoginFolderTests.SavedAccount()!;
        Assert.Equal("n.2.2", saved.RefreshToken);
        Assert.Equal(new string?[6], [saved.DisplayName, saved.Xuid, saved.XboxLiveToken, saved.XboxLiveUhs, saved.UpdateToken, saved.UpdateUhs]);
        Assert.NotEqual(earlierKey, saved.DeviceKeyPkcs8);

        // The next start of the daemon uses the saved login.
        await using ConnectedDaemon daemon = await ConnectedDaemon.StartAsync(_xbox, port =>
        {
            var commands = new SocketCommandInterface(port, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
            SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", false);
            return commands;
        });
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("login").WaitAsync(ConnectedDaemon.Limit));
        JsonElement status = await daemon.WaitForStatusAsync(answer =>
        {
            Assert.NotEqual("name-of-o", ConnectedDaemon.Text(answer, "accountDisplayName"));
            return ConnectedDaemon.Flag(answer, "isLoggedIn");
        }, ConnectedDaemon.Limit);
        Assert.Equal("name-of-n", ConnectedDaemon.Text(status, "accountDisplayName"));
        Assert.Equal(["n.2.1", "n.2.2"], _xbox.Sent);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleAccess("n.2.3"), SharedLoginFolderTests.SavedAccount()!.XboxLiveToken);
        Assert.False(daemon.AskedForACode);
    }

    // The sign-in hears of the end in two ways: through its open request, and by itself. The request can end the sign-in
    // inside the call that cancels it, before that call has told anybody else, or a moment later.
    [Theory]
    [InlineData("stop", true)]
    [InlineData("stop", false)]
    [InlineData("stop, then cancel", true)]
    [InlineData("stop, then cancel", false)]
    [InlineData("cancel", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel, then stop", true)]
    [InlineData("cancel, then stop", false)]
    public async Task WhoEndsTheSignInFirstDecidesWhichLoginStaysAsync(string order, bool requestHearsFirst)
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        using var microsoft = new OpenRequest(_xbox, "user.auth.xboxlive.com", requestHearsFirst);
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(microsoft, disposeHandler: false));
        using var stop = new CancellationTokenSource();
        using CancellationTokenSource signIn = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        // On the pool, so that nothing of the test's own context comes between the request and the sign-in.
        Task import = Task.Run(() => account.ImportAndLoginAsync(_xbox.Handover("n"), "", signIn.Token, stop.Token));
        await microsoft.Asked.Task.WaitAsync(ConnectedDaemon.Limit);

        foreach (string end in order.Split(", then "))
        {
            await (end == "stop" ? stop : signIn).CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => import.WaitAsync(ConnectedDaemon.Limit));

        string expected = order.StartsWith("stop", StringComparison.Ordinal) ? "n.2.2" : "o.1.1";
        Assert.Equal(expected, SharedLoginFolderTests.SavedRefreshToken());
        Assert.False(XboxAccountManager.SaveUnsavedRenewal());
        Assert.Equal(expected, SharedLoginFolderTests.LoadWith(_xbox).Account.RefreshToken);
    }

    // The stop meets the sign-in at the renewal and at the requests after it, from another thread each time. In every other
    // run Xbox Live answers in the same moment, and in the rest it does not answer any more.
    [Fact]
    public async Task AStopNeverLosesARenewedLoginAsync()
    {
        string[] services = ["login.live.com", "user.auth.xboxlive.com", "xsts.auth.xboxlive.com"];
        var lost = new List<string>();
        for (int run = 1; run <= 200; run++)
        {
            string service = services[run % services.Length];
            XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
            bool answers = run % 2 == 1;
            using var microsoft = new OpenRequest(_xbox, service, endsInsideTheCancel: !answers);
            // Once the refresh token was sent, a stop does not end that request.
            bool isTheRenewal = service == "login.live.com";
            TaskCompletionSource? answer = isTheRenewal ? _xbox.HoldNext() : null;
            HttpMessageHandler asked = isTheRenewal ? _xbox : microsoft;
            SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(asked, disposeHandler: false));
            using var stop = new CancellationTokenSource();
            using CancellationTokenSource signIn = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            string sent = _xbox.Handover("n");
            Task import = Task.Run(() => account.ImportAndLoginAsync(sent, "", signIn.Token, stop.Token));
            int runs = run;
            await (isTheRenewal ? ConcurrentPrefillTests.WaitUntilAsync(() => _xbox.Sent.Count == runs) : microsoft.Asked.Task.WaitAsync(ConnectedDaemon.Limit));

            using var together = new Barrier(2);
            Task stopping = Task.Run(() =>
            {
                together.SignalAndWait();
                stop.Cancel();
            });
            await Task.Run(() =>
            {
                together.SignalAndWait();
                answer?.SetResult();
                if (answers) { microsoft.MayGoOn.TrySetResult(); }
            });
            await stopping;
            Exception? ended = await Record.ExceptionAsync(() => import.WaitAsync(ConnectedDaemon.Limit));

            string? saved = SharedLoginFolderTests.SavedRefreshToken();
            if (ended is not (null or OperationCanceledException)) { lost.Add($"run {run} at {service} ended with {ended.Message}"); }
            if (saved != $"n.{run}.2") { lost.Add($"run {run} at {service} left {saved ?? "no login"} in the file"); }
        }

        Assert.True(lost.Count == 0, $"{lost.Count} of 200 stops lost the login:\n{string.Join("\n", lost.Take(5))}");
    }

    /// <summary>Ends the sign-in with the first request to one service: after Microsoft's answer, or before Xbox Live's.</summary>
    private sealed class EndsAt(HttpMessageHandler inner, string service, Action end) : DelegatingHandler(inner)
    {
        private bool _ended;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_ended || request.RequestUri!.Host != service) { return await base.SendAsync(request, cancellationToken); }

            _ended = true;
            if (service == "login.live.com")
            {
                HttpResponseMessage answer = await base.SendAsync(request, cancellationToken);
                end();
                return answer;
            }
            end();
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>
    /// Leaves the first request to one service open until it may go on or is canceled. The request can end inside the call
    /// that cancels it. What was registered on the same token earlier hears of the cancel only after that.
    /// </summary>
    private sealed class OpenRequest(HttpMessageHandler inner, string service, bool endsInsideTheCancel) : DelegatingHandler(inner)
    {
        private bool _held;

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource MayGoOn { get; } =
            new(endsInsideTheCancel ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!_held && request.RequestUri!.Host == service)
            {
                _held = true;
                using CancellationTokenRegistration cancel = cancellationToken.Register(() => MayGoOn.TrySetCanceled(cancellationToken));
                Asked.SetResult();
                await MayGoOn.Task;
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}

using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

/// <summary>
/// The manager hands over a login, and the daemon stops or a person cancels before the sign-in ends. Microsoft can have
/// spent the handed over refresh token by then, so a stop keeps the new one. A person's cancel keeps the earlier login.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class StopDuringAHandedOverLoginTests : IDisposable
{
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();

    public void Dispose()
    {
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    [Fact]
    public async Task AStopBeforeTheXboxTokensArriveSavesNothingOfTheEarlierAccountAsync()
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        string earlierKey = account.Account.DeviceKeyPkcs8;
        using var stop = new CancellationTokenSource();
        using CancellationTokenSource signIn = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        _xbox.Answering = stop.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => account.ImportAndLoginAsync(_xbox.Handover("n"), "", signIn.Token, stop.Token));
        _xbox.Answering = null;

        XboxAccount saved = SharedLoginFolderTests.SavedAccount()!;
        Assert.Equal("n.2.2", saved.RefreshToken);
        Assert.NotEqual(earlierKey, saved.DeviceKeyPkcs8);
        string?[] ofTheEarlierAccount = [saved.DisplayName, saved.Xuid, saved.XboxLiveToken, saved.XboxLiveUhs, saved.UpdateToken, saved.UpdateUhs];
        Assert.All(ofTheEarlierAccount, Assert.Null);

        XboxAccountManager next = SharedLoginFolderTests.LoadWith(_xbox);
        Assert.Null(next.DisplayName);
        await next.LoginAsync(interactive: false);

        Assert.Equal(["n.2.1", "n.2.2"], _xbox.Sent);
        Assert.Equal("name-of-n", next.DisplayName);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader("n.2.3"), next.TitleHubAuthorizationHeader);
    }

    [Fact]
    public async Task AStopAtAnyMomentOfARenewalKeepsTheRenewedLoginAsync()
    {
        for (int run = 1; run <= 200; run++)
        {
            XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
            using var stop = new CancellationTokenSource();
            using CancellationTokenSource signIn = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            TaskCompletionSource answer = _xbox.HoldNext();
            Task import = account.ImportAndLoginAsync(_xbox.Handover("n"), "", signIn.Token, stop.Token);
            Assert.Equal(run, _xbox.Sent.Count);

            using var together = new Barrier(2);
            Task stopping = Task.Run(() =>
            {
                together.SignalAndWait();
                stop.Cancel();
            });
            await Task.Run(() =>
            {
                together.SignalAndWait();
                answer.SetResult();
            });
            await stopping;
            Exception? ended = await Record.ExceptionAsync(() => import.WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.True(ended is null or OperationCanceledException, $"run {run} ended with {ended}");
            Assert.Equal($"n.{run}.2", SharedLoginFolderTests.SavedRefreshToken());
        }
    }

    // Both can come, and the first one counts. The request that is open then ends before the cancel has told everybody.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheFirstOfAStopAndACancelDecidesAsync(bool stopFirst)
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        using var xbox = new EndsInsideTheCancel(_xbox);
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox, disposeHandler: false));
        using var stop = new CancellationTokenSource();
        using CancellationTokenSource signIn = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        // Without the test's own context, which would move the end of the sign-in out of the cancel.
        Task import = Task.Run(() => account.ImportAndLoginAsync(_xbox.Handover("n"), "", signIn.Token, stop.Token));
        await xbox.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (!stopFirst) { await signIn.CancelAsync(); }
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => import.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(stopFirst ? "n.2.2" : "o.1.1", SharedLoginFolderTests.SavedRefreshToken());
    }

    /// <summary>
    /// Leaves the first request for an Xbox token open. A cancel ends it, and everything that waits for it goes on inside
    /// the cancel's own call. What was registered on the same token earlier hears of the cancel only after that.
    /// </summary>
    private sealed class EndsInsideTheCancel(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "user.auth.xboxlive.com") { return await base.SendAsync(request, cancellationToken); }

            var ended = new TaskCompletionSource<HttpResponseMessage>();
            using CancellationTokenRegistration cancel = cancellationToken.Register(() => ended.TrySetCanceled(cancellationToken));
            Asked.TrySetResult();
            return await ended.Task;
        }
    }
}

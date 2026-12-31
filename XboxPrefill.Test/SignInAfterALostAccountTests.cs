using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A person signs in again right after Xbox Live refused the account, while the message about it is still going out or a
/// run of the earlier account still stops. The sign-in counts from its first moment, and waits for both by itself.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class SignInAfterALostAccountTests : IDisposable
{
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly TaskCompletionSource _runStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The run "stuck" ignores its cancel until this is set.
    private readonly TaskCompletionSource _runEnds = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        SocketCommandInterface.RunDrainLimit = TimeSpan.FromSeconds(25);
        _runEnds.TrySetResult();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ACancelEndsASignInThatWaitsForTheRefusalMessageAsync(string command)
    {
        await using ConnectedDaemon daemon = await StartSignedInAsync();
        SemaphoreSlim held = await daemon.HoldMessagesAsync();
        Task<JsonElement> signIn;
        Task<JsonElement> cancel;
        try
        {
            await LoseTheAccountAsync(daemon);
            signIn = SignInAsync(daemon, command);
            await daemon.WaitForStatusAsync(status => ConnectedDaemon.Flag(status, "isLoggingIn"), TimeSpan.FromSeconds(1));

            // The cancel sends a message of its own, so it is answered once the held client reads again, and a status
            // command waits behind it.
            cancel = daemon.SendAsync("cancel-login");
            await ConcurrentPrefillTests.WaitUntilAsync(() => !(bool)SavedLoginOutlivesRefusedReadsTests.PrivateField(daemon.Commands, "_isLoggingIn"))
                .WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            held.Release();
        }
        ConnectedDaemon.AssertSuccess(await cancel.WaitAsync(ConnectedDaemon.Limit));
        ConnectedDaemon.AssertSuccess(await signIn.WaitAsync(ConnectedDaemon.Limit));

        await Task.Delay(300);
        JsonElement after = await daemon.StatusAsync();
        Assert.False(ConnectedDaemon.Flag(after, "isLoggingIn"), "the canceled sign-in started after all");
        Assert.False(ConnectedDaemon.Flag(after, "isLoggedIn"));
        AssertNothingAsked(daemon);
    }

    // Straight to the handlers: over the socket the second sign-in and the log out wait behind the first one's answer.
    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ASecondSignInAndALogOutKnowTheOneThatWaitsForTheRefusalMessageAsync(string command)
    {
        await using ConnectedDaemon daemon = await StartSignedInAsync();
        SemaphoreSlim held = await daemon.HoldMessagesAsync();
        Task<CommandResponse> first;
        Task<CommandResponse> second;
        Task<CommandResponse> logOut;
        try
        {
            await LoseTheAccountAsync(daemon);
            string handover = _xbox.Handover("n");
            first = daemon.Commands.HandleCommandAsync(ConnectedDaemon.SignInRequest(command, handover), CancellationToken.None);
            second = daemon.Commands.HandleCommandAsync(ConnectedDaemon.SignInRequest(command, handover), CancellationToken.None);
            logOut = daemon.Commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);
        }
        finally
        {
            held.Release();
        }

        Assert.True((await first.WaitAsync(ConnectedDaemon.Limit)).Success);
        CommandResponse alreadyRuns = await second.WaitAsync(ConnectedDaemon.Limit);
        Assert.Equal(command == "login" ? "Login already in progress" : "A login is already in progress", alreadyRuns.Message ?? alreadyRuns.Error);
        CommandResponse loggedOut = await logOut.WaitAsync(ConnectedDaemon.Limit);
        Assert.True(loggedOut.Success, loggedOut.Error);
        await Task.Delay(300);
        JsonElement after = await daemon.StatusAsync();
        Assert.False(ConnectedDaemon.Flag(after, "isLoggedIn"), "the sign-in went on after the log out");
        Assert.False(ConnectedDaemon.Flag(after, "isLoggingIn"), "the sign-in still runs after the log out");
        AssertNothingAsked(daemon);
        Assert.False(File.Exists(AppConfig.AccountSettingsStorePath));
    }

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task OnlyAPersonsCancelIsAnnouncedAsTheEndOfASignInAsync(string command)
    {
        await using (ConnectedDaemon canceled = await StartOpenSignInAsync(command))
        {
            ConnectedDaemon.AssertSuccess(await canceled.SendAsync("cancel-login").WaitAsync(ConnectedDaemon.Limit));

            JsonElement ended = await canceled.WaitForStateAsync("awaiting-login");
            Assert.Null(ConnectedDaemon.Text(ended, "errorCode"));
        }

        await using ConnectedDaemon stopped = await StartOpenSignInAsync(command);
        // The first thing a stop does. The rest of it closes the connection, which would hide the message.
        await ((CancellationTokenSource)SavedLoginOutlivesRefusedReadsTests.PrivateField(stopped.Commands, "_cts")).CancelAsync();
        await ((Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(stopped.Commands, "_loginTask")).WaitAsync(ConnectedDaemon.Limit);
        // Its answer comes after everything that was sent before.
        await stopped.StatusAsync();

        Assert.Empty(stopped.States);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ASignInWaitsForTheRunOfTheLostAccountToEndAsync(string command)
    {
        await using ConnectedDaemon daemon = await StartSignedInAsync();
        await LoseTheAccountDuringARunAsync(daemon);

        ConnectedDaemon.AssertSuccess(await SignInAsync(daemon, command).WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggingIn"));
        await Task.Delay(300);
        AssertNothingAsked(daemon);

        _runEnds.SetResult();
        if (command == "login")
        {
            await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.AskedForACode);
        }
        else
        {
            await daemon.WaitForStateAsync("logged-in");
            Assert.Equal(["n.2.1"], _xbox.Sent);
        }
    }

    // The limit runs from the start of the sign-in, so the wait for the message about the refused account is part of it.
    [Theory]
    [InlineData("login", false)]
    [InlineData("provide-auto-login", false)]
    [InlineData("login", true)]
    [InlineData("provide-auto-login", true)]
    public async Task ASignInGivesUpOnARunThatDoesNotEndAsync(string command, bool messageHeld)
    {
        SocketCommandInterface.RunDrainLimit = TimeSpan.FromMilliseconds(500);
        await using ConnectedDaemon daemon = await StartSignedInAsync();
        SemaphoreSlim? held = messageHeld ? await daemon.HoldMessagesAsync() : null;
        JsonElement failed;
        try
        {
            await LoseTheAccountDuringARunAsync(daemon);
            _ = SignInAsync(daemon, command);
            await daemon.WaitForStatusAsync(status => ConnectedDaemon.Flag(status, "isLoggingIn"), ConnectedDaemon.Limit);
            // The sign-in counts as running until its own message is out, which waits for the held client too.
            failed = await daemon.WaitForStatusAsync(status => ConnectedDaemon.Text(status, "signInFailure") != null, TimeSpan.FromSeconds(2));
        }
        finally
        {
            held?.Release();
        }

        Assert.Equal("prefill-active", ConnectedDaemon.Text(failed, "signInFailure"));
        Assert.True(ConnectedDaemon.Flag(failed, "isPrefilling"), "the sign-in ended the run");
        JsonElement ended = await daemon.WaitForStateAsync("awaiting-login");
        Assert.Equal("login-failed", ConnectedDaemon.Text(ended, "errorCode"));
        Assert.Equal("prefill-active", ConnectedDaemon.Text(ended, "reasonCode"));
        Assert.Equal(ConnectedDaemon.Text(failed, "signInFailureMessage"), ConnectedDaemon.Text(ended, "message"));
        AssertNothingAsked(daemon);

        SocketCommandInterface.RunDrainLimit = TimeSpan.FromSeconds(25);
        ConnectedDaemon.AssertSuccess(await SignInAsync(daemon, command).WaitAsync(ConnectedDaemon.Limit));
        JsonElement next = await daemon.StatusAsync();
        Assert.True(ConnectedDaemon.Flag(next, "isLoggingIn"));
        Assert.Null(ConnectedDaemon.Text(next, "signInFailure"));
        Assert.Null(ConnectedDaemon.Text(next, "signInFailureMessage"));
        _runEnds.SetResult();
    }

    [Theory]
    [InlineData("login", "cancel-login")]
    [InlineData("login", "logout")]
    [InlineData("provide-auto-login", "cancel-login")]
    [InlineData("provide-auto-login", "logout")]
    public async Task ASignInThatWaitsForARunEndsWithinASecondAsync(string command, string end)
    {
        await using ConnectedDaemon daemon = await StartSignedInAsync();
        await LoseTheAccountDuringARunAsync(daemon);
        ConnectedDaemon.AssertSuccess(await SignInAsync(daemon, command).WaitAsync(ConnectedDaemon.Limit));

        Task<JsonElement> ending = daemon.SendAsync(end);
        JsonElement status = await daemon.WaitForStatusAsync(
            answer => !ConnectedDaemon.Flag(answer, "isLoggingIn"), TimeSpan.FromSeconds(1));

        Assert.True(ConnectedDaemon.Flag(status, "isPrefilling"), "the run ended, so this proves nothing");
        Assert.Null(ConnectedDaemon.Text(status, "signInFailure"));
        // A log out still waits for the run.
        _runEnds.SetResult();
        ConnectedDaemon.AssertSuccess(await ending.WaitAsync(ConnectedDaemon.Limit));
        AssertNothingAsked(daemon);
    }

    private Task<JsonElement> SignInAsync(ConnectedDaemon daemon, string command)
        => daemon.SendAsync(ConnectedDaemon.SignInRequest(command, _xbox.Handover("n")));

    private void AssertNothingAsked(ConnectedDaemon daemon)
    {
        Assert.Empty(_xbox.Sent);
        Assert.False(daemon.AskedForACode);
    }

    // A signed-in daemon. Microsoft no longer renews its login, so the next log in asks for a code.
    private Task<ConnectedDaemon> StartSignedInAsync()
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        _xbox.Spend("o.1.1");
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        return ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(port, account, _xbox, async (_, _) =>
        {
            _runStarted.TrySetResult();
            await _runEnds.Task;
        }));
    }

    // Xbox Live refuses the access token of the library.
    private async Task LoseTheAccountAsync(ConnectedDaemon daemon)
    {
        _xbox.RefusedAccess = SharedLoginFolderTests.XboxAccounts.TitleAccess("o.1.1");
        _xbox.RefuseNow.TrySetResult();
        _ = daemon.SendAsync("get-owned-games");
        await daemon.WaitForStateAsync("auth-required");
    }

    private async Task LoseTheAccountDuringARunAsync(ConnectedDaemon daemon)
    {
        await daemon.StartRunAsync("stuck");
        await _runStarted.Task.WaitAsync(ConnectedDaemon.Limit);
        await LoseTheAccountAsync(daemon);
        Assert.NotNull(daemon.RunState("stuck"));
    }

    // A sign-in that waits for the person's code, or for Microsoft.
    private async Task<ConnectedDaemon> StartOpenSignInAsync(string command)
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        _xbox.Spend(SharedLoginFolderTests.SavedRefreshToken()!);
        _xbox.Sent.Clear();
        ConnectedDaemon daemon = await ConnectedDaemon.StartAsync(_xbox, port => new SocketCommandInterface(port));
        if (command != "login") { _xbox.HoldNext(); }
        ConnectedDaemon.AssertSuccess(await SignInAsync(daemon, command).WaitAsync(ConnectedDaemon.Limit));
        await ConcurrentPrefillTests.WaitUntilAsync(() => command == "login" ? daemon.AskedForACode : _xbox.Sent.Count == 1);
        return daemon;
    }
}

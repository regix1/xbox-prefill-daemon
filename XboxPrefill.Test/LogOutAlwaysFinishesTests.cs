using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A log out finishes although its client is gone, a run does not end or Microsoft does not answer, and nothing that ends
/// after it brings the signed-out login back.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class LogOutAlwaysFinishesTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    // A log out gives up on a held renewal after 8 seconds, and has a delete left then.
    private static readonly TimeSpan LogOutLimit = TimeSpan.FromSeconds(10);

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly CacheStatusClock _clock = new(DateTimeOffset.UtcNow);
    private readonly TaskCompletionSource _runStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The run "stuck" ignores its cancel until this is set.
    private readonly TaskCompletionSource _runEnds = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose()
    {
        _runEnds.TrySetResult();
        SharedLoginFolderTests.OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    [Fact]
    public async Task ALogOutFinishesAfterItsClientIsGoneAsync()
    {
        await using ConnectedDaemon daemon = await StartAsync(SavedAccount());
        await StartStuckRunAsync(daemon);
        _ = daemon.SendAsync("logout");
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("stuck") == "canceling");

        daemon.Disconnect();
        await Task.Delay(300);
        _runEnds.SetResult();

        await ConcurrentPrefillTests.WaitUntilAsync(
            () => !(bool)SavedLoginOutlivesRefusedReadsTests.PrivateField(daemon.Commands, "_isLoggedIn"));
        await ConcurrentPrefillTests.WaitUntilAsync(() => !File.Exists(AccountPath));
        CommandResponse answer = await daemon.Commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
        StatusData status = Assert.IsType<StatusData>(answer.Data);
        Assert.False(status.IsLoggedIn);
        Assert.False(status.IsLoggingIn);
        Assert.Null(status.AccountDisplayName);
    }

    [Fact]
    public async Task ALogOutFinishesAlthoughARunNeverEndsAsync()
    {
        XboxAccountManager account = SavedAccount();
        await using ConnectedDaemon daemon = await StartAsync(account);
        await StartStuckRunAsync(daemon);

        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("logout").WaitAsync(LogOutLimit));
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("login").WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggingIn"));
        // Before the run ends, or the sign-in would ask Microsoft for a code.
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("cancel-login").WaitAsync(ConnectedDaemon.Limit));

        // The run renews its login with the last thing it does.
        SharedLoginFolderTests.RunOut(account);
        Assert.NotNull(await Record.ExceptionAsync(() => account.LoginAsync(interactive: false)));
        Assert.Equal(["o.1.1"], _xbox.Sent);
        _runEnds.SetResult();
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("stuck") == null);
        Assert.False(File.Exists(AccountPath));
    }

    // Closing the session waits for the renewal of the read, so without a limit the log out would wait with it.
    [Fact]
    public async Task ALogOutFinishesAlthoughTheRenewalOfAReadGetsNoAnswerAsync()
    {
        XboxAccountManager account = SavedAccount();
        await using ConnectedDaemon daemon = await StartAsync(account);
        TaskCompletionSource answer = await HoldARenewalAsync(daemon, account);

        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("logout").WaitAsync(LogOutLimit));
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));

        answer.SetResult();
        await ConcurrentPrefillTests.WaitUntilAsync(() => account.Account == null);
        Assert.False(File.Exists(AccountPath), "the renewal wrote the signed-out login back");
    }

    // The folder is refused only for the second delete, and works again afterwards. The renewal of a read is answered
    // then, or a login that was never saved is still in memory.
    [Theory]
    [InlineData("held renewal")]
    [InlineData("unsaved login")]
    public async Task ALogOutWhoseSecondDeleteFailsBringsNoLoginBackAsync(string left)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SavedAccount();
        await using (ConnectedDaemon daemon = await StartAsync(account))
        {
            TaskCompletionSource? answer = left == "held renewal" ? await HoldARenewalAsync(daemon, account) : null;
            if (left == "unsaved login") { await _xbox.SignInUnsavedAsync(SharedLoginFolderTests.LoadWith(_xbox), "n"); }
            await StartStuckRunAsync(daemon);
            Task<JsonElement> logOut = daemon.SendAsync("logout");
            await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("stuck") == "canceling");
            Assert.False(File.Exists(AccountPath), "the log out waited for the run before its first delete");

            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            _runEnds.SetResult();
            JsonElement failed = await logOut.WaitAsync(LogOutLimit);
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();

            Assert.False(ConnectedDaemon.Flag(failed, "success"), "the log out did not say that a delete failed");
            answer?.SetResult();
            _clock.Advance(TimeSpan.FromSeconds(5));
            Assert.False(File.Exists(AccountPath), "the timer wrote the signed-out login");
        }
        Assert.False(File.Exists(AccountPath), "the signed-out login is in the file again");
    }

    /// <summary>
    /// The timer, the stop and the late refusal also pass with the released daemon, which ended a sign-in it could not
    /// save and so never had a login in memory without a file. They guard the login that can be there now.
    /// </summary>
    [Theory]
    [InlineData("held renewal")]
    [InlineData("timer")]
    [InlineData("stop")]
    [InlineData("late refusal")]
    [InlineData("unsaved sign-in, timer during the log out")]
    [InlineData("unsaved sign-in, stop during the log out")]
    public async Task NothingBringsASignedOutLoginBackAsync(string late)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SavedAccount();
        ConnectedDaemon daemon = await StartAsync(account);
        try
        {
            TaskCompletionSource? answer = null;
            switch (late)
            {
                case "held renewal":
                    answer = await HoldARenewalAsync(daemon, account);
                    break;
                case "timer" or "stop":
                    SharedLoginFolderTests.RunOut(account);
                    _xbox.Answering = SavedLoginOutlivesRefusedReadsTests.RefuseFolder;
                    await Assert.ThrowsAnyAsync<IOException>(() => account.LoginAsync(interactive: false));
                    _xbox.Answering = null;
                    SavedLoginOutlivesRefusedReadsTests.OpenFolder();
                    break;
                case "late refusal":
                    _xbox.RefusedAccess = account.Account.XboxLiveToken;
                    _ = daemon.SendAsync("get-owned-games");
                    await _xbox.RefusedRead.Task.WaitAsync(ConnectedDaemon.Limit);
                    break;
                default:
                    await _xbox.SignInUnsavedAsync(SharedLoginFolderTests.LoadWith(_xbox), "n");
                    await StartStuckRunAsync(daemon);
                    break;
            }

            Task<JsonElement> logOut = daemon.SendAsync("logout");
            if (late.StartsWith("unsaved", StringComparison.Ordinal))
            {
                // The folder works again and the log out waits for the run, between its two deletes.
                await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("stuck") == "canceling");
                if (late.Contains("timer", StringComparison.Ordinal)) { _clock.Advance(TimeSpan.FromSeconds(5)); }
                else { XboxAccountManager.SaveUnsavedRenewal(wait: true); }
                Assert.False(File.Exists(AccountPath), "the login was saved between the two deletes");
                _runEnds.SetResult();
            }
            ConnectedDaemon.AssertSuccess(await logOut.WaitAsync(LogOutLimit));

            answer?.SetResult();
            _xbox.RefuseNow.TrySetResult();
            _clock.Advance(TimeSpan.FromSeconds(60));
            await daemon.StatusAsync();
            Assert.DoesNotContain("auth-required", daemon.States);
            Assert.False(File.Exists(AccountPath), "the signed-out login is in the file again");
        }
        finally
        {
            await daemon.DisposeAsync();
        }
        Assert.False(File.Exists(AccountPath), "the stop wrote the signed-out login");
    }

    private Task<ConnectedDaemon> StartAsync(XboxAccountManager account)
        => ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(port, account, _xbox, async (_, _) =>
        {
            _runStarted.TrySetResult();
            await _runEnds.Task;
        }, _clock));

    private XboxAccountManager SavedAccount()
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        return SharedLoginFolderTests.LoadWith(_xbox);
    }

    private async Task StartStuckRunAsync(ConnectedDaemon daemon)
    {
        await daemon.StartRunAsync("stuck");
        await _runStarted.Task.WaitAsync(ConnectedDaemon.Limit);
    }

    // A read whose renewal Microsoft has not answered yet.
    private async Task<TaskCompletionSource> HoldARenewalAsync(ConnectedDaemon daemon, XboxAccountManager account)
    {
        SharedLoginFolderTests.RunOut(account);
        TaskCompletionSource answer = _xbox.HoldNext();
        _ = daemon.SendAsync("get-owned-games");
        await ConcurrentPrefillTests.WaitUntilAsync(() => _xbox.Sent.Count == 1);
        return answer;
    }
}

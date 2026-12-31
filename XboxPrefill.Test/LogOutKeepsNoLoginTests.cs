using System.Text.Json;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A log out deletes the login file, waits for the runs and deletes the file again. Whatever comes in between, or goes
/// wrong with the second delete, no login may be in the file afterwards.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class LogOutKeepsNoLoginTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly CacheStatusClock _clock = new(DateTimeOffset.UtcNow);
    private readonly TaskCompletionSource _runWorks = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // The run "stubborn" does not listen to its cancel and ends only when this is set.
    private readonly TaskCompletionSource _runMayEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What the daemon has of a login besides the file when the person logs out.</summary>
    public enum Left
    {
        ARenewalOnItsWay,
        ARenewalOnlyInMemory,
        ASignInOnlyInMemory
    }

    /// <summary>When Microsoft answers the renewal that was on its way.</summary>
    public enum Moment
    {
        Never,
        BeforeTheFolderRefuses,
        WhileTheFolderRefuses,
        AfterTheFolderWorks
    }

    public void Dispose()
    {
        _runMayEnd.TrySetResult();
        SharedLoginFolderTests.OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // The folder refuses the second delete and works again afterwards. A renewal is answered at any moment around that.
    // The released daemon passes the last three, which guard the logins that can be in memory now. A log out closes the
    // session, which waits for its renewal, so it takes up to 8 seconds while that gets no answer.
    [Theory]
    [InlineData(Left.ARenewalOnItsWay, Moment.BeforeTheFolderRefuses)]
    [InlineData(Left.ARenewalOnItsWay, Moment.AfterTheFolderWorks)]
    [InlineData(Left.ARenewalOnItsWay, Moment.WhileTheFolderRefuses)]
    [InlineData(Left.ARenewalOnlyInMemory, Moment.Never)]
    [InlineData(Left.ASignInOnlyInMemory, Moment.Never)]
    public async Task ALogOutThatCannotDeleteTheFileAgainStillForgetsTheLoginAsync(Left left, Moment answered)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = _xbox.SignedInAccount();
        await using (ConnectedDaemon daemon = await StartWithAStubbornRunAsync(account))
        {
            (TaskCompletionSource? answer, Task renewal) = await LeaveAsync(left, daemon, account);
            async Task AnswerAtAsync(Moment moment)
            {
                if (answered != moment) { return; }
                answer!.SetResult();
                await renewal.WaitAsync(ConnectedDaemon.Limit);
            }
            Task<JsonElement> logOut = await LogOutUntilTheRunIsWaitedForAsync(daemon);

            await AnswerAtAsync(Moment.BeforeTheFolderRefuses);
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            _runMayEnd.SetResult();
            await AnswerAtAsync(Moment.WhileTheFolderRefuses);
            bool ended = await EndsWithinAsync(logOut, TimeSpan.FromSeconds(10));
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            Assert.True(ended, "the log out was not answered within 10 seconds");
            Assert.False(ConnectedDaemon.Flag(await logOut, "success"), "the log out hides that the second delete failed");

            await AnswerAtAsync(Moment.AfterTheFolderWorks);
            AssertNoLogin("after the log out");
            // Every try of the save timer that could still come.
            foreach (int seconds in new[] { 5, 10, 60 })
            {
                _clock.Advance(TimeSpan.FromSeconds(seconds));
                AssertNoLogin("after the save timer");
            }
        }
        AssertNoLogin("after the stop");
    }

    [Fact]
    public async Task ALogOutIsAnsweredAlthoughARunNeverEndsAsync()
    {
        XboxAccountManager account = _xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartWithAStubbornRunAsync(account);

        Task<JsonElement> logOut = daemon.SendAsync("logout");
        Assert.True(await EndsWithinAsync(logOut, TimeSpan.FromSeconds(10)), "the log out was not answered within 10 seconds");
        ConnectedDaemon.AssertSuccess(await logOut);
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
        Task<JsonElement> login = daemon.SendAsync("login");
        Assert.True(await EndsWithinAsync(login, TimeSpan.FromSeconds(1)), "the next Log in was not answered at once");
        ConnectedDaemon.AssertSuccess(await login);
        // Before the run ends, or the sign-in would ask Microsoft for a code.
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("cancel-login").WaitAsync(ConnectedDaemon.Limit));

        // The last thing the run does is to renew the login it began with.
        SharedLoginFolderTests.RunOut(account);
        _ = await Record.ExceptionAsync(() => account.LoginAsync(interactive: false));
        _runMayEnd.SetResult();
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("stubborn") == null);
        AssertNoLogin("after the run ended");
        _clock.Advance(TimeSpan.FromSeconds(60));
        AssertNoLogin("after the save timer");
    }

    // The container is stopped while the log out waits for a run, and what was left of the login is answered or saved in
    // that moment. The released daemon told the manager at the first one that the account was refused. It passes the
    // second one, and never had a sign-in only in memory.
    [Theory]
    [InlineData(Left.ARenewalOnItsWay)]
    [InlineData(Left.ARenewalOnlyInMemory)]
    [InlineData(Left.ASignInOnlyInMemory)]
    public async Task AStopBetweenTheTwoDeletesSavesNoLoginAsync(Left left)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = _xbox.SignedInAccount();
        await using (ConnectedDaemon daemon = await StartWithAStubbornRunAsync(account))
        {
            (TaskCompletionSource? answer, _) = await LeaveAsync(left, daemon, account);
            _ = await LogOutUntilTheRunIsWaitedForAsync(daemon);

            Task stop = daemon.Commands.StopAsync();
            answer?.SetResult();
            _runMayEnd.SetResult();
            await stop.WaitAsync(ConnectedDaemon.Limit);
            Assert.DoesNotContain("auth-required", daemon.States);
            AssertNoLogin("after the stop");
        }
        Assert.Null(SharedLoginFolderTests.LoadWith(_xbox).Account);
    }

    private static void AssertNoLogin(string moment) => Assert.False(File.Exists(AccountPath), $"the signed-out login is in the file {moment}");

    private static async Task<bool> EndsWithinAsync(Task task, TimeSpan limit) => await Task.WhenAny(task, Task.Delay(limit)) == task;

    private async Task<ConnectedDaemon> StartWithAStubbornRunAsync(XboxAccountManager account)
    {
        ConnectedDaemon daemon = await ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(port, account, _xbox, async (_, _) =>
        {
            _runWorks.TrySetResult();
            await _runMayEnd.Task;
        }, _clock));
        await daemon.StartRunAsync("stubborn");
        await _runWorks.Task.WaitAsync(ConnectedDaemon.Limit);
        return daemon;
    }

    // Returns once the first delete is done and the log out waits for the run.
    private static async Task<Task<JsonElement>> LogOutUntilTheRunIsWaitedForAsync(ConnectedDaemon daemon)
    {
        Task<JsonElement> logOut = daemon.SendAsync("logout");
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("stubborn") == "canceling");
        AssertNoLogin("after the first delete");
        return logOut;
    }

    // Returns the answer Microsoft still owes with the read that waits for it, or no answer when nothing is on its way.
    private async Task<(TaskCompletionSource? Answer, Task Renewal)> LeaveAsync(Left left, ConnectedDaemon daemon, XboxAccountManager account)
    {
        if (left == Left.ASignInOnlyInMemory)
        {
            await _xbox.SignInUnsavedAsync(SharedLoginFolderTests.LoadWith(_xbox), "n");
            return (null, Task.CompletedTask);
        }
        SharedLoginFolderTests.RunOut(account);
        if (left == Left.ARenewalOnlyInMemory)
        {
            await _xbox.RenewUnsavedAsync(account);
            return (null, Task.CompletedTask);
        }
        TaskCompletionSource answer = _xbox.HoldNext();
        Task<JsonElement> read = daemon.SendAsync("get-owned-games");
        await ConcurrentPrefillTests.WaitUntilAsync(() => _xbox.Sent.Count == 1);
        return (answer, read);
    }
}

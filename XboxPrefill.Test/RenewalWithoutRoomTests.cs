using System.Diagnostics;
using System.Text.Json;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Microsoft has answered a renewal, so the earlier login is spent, and the new one cannot be written. It gets into the
/// file as soon as there is a way: at once in a new file, soon after when the folder works again, and at the latest at a
/// stop.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class RenewalWithoutRoomTests : IDisposable
{
    // The seconds between one failed save and the next try. The last one repeats.
    private static readonly int[] Delays = [5, 10, 20, 40, 60, 60, 60];

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly CacheStatusClock _clock = new(DateTimeOffset.UtcNow);

    public void Dispose()
    {
        SharedLoginFolderTests.OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // The file reserved for the answer is gone when Microsoft answers, and the folder has room for a new one.
    [Fact]
    public async Task ARenewalThatCannotUseItsReservedFileIsSavedInANewOneAsync()
    {
        XboxAccountManager account = _xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartAsync(account);
        SharedLoginFolderTests.RunOut(account);
        int reserved = 0;
        _xbox.Answering = () =>
        {
            foreach (string path in Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"))
            {
                File.Delete(path);
                reserved++;
            }
        };

        JsonElement read = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);

        Assert.Equal(1, reserved);
        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
        ConnectedDaemon.AssertSuccess(read);
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.tmp"));
    }

    [Fact]
    public async Task ARenewalThatCannotBeSavedIsTriedAgainAfterEachDelayAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        var wrong = new List<string>();
        for (int failedTries = 0; failedTries < Delays.Length; failedTries++)
        {
            XboxAccountManager account = _xbox.SignedInAccount();
            string earlier = account.Account.RefreshToken;
            await using ConnectedDaemon daemon = await StartAsync(account);
            await FailToSaveARenewalAsync(account);
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            foreach (int delay in Delays.Take(failedTries)) { _clock.Advance(TimeSpan.FromSeconds(delay)); }
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();

            _clock.Advance(TimeSpan.FromSeconds(Delays[failedTries] - 1));
            if (SharedLoginFolderTests.SavedRefreshToken() != earlier) { wrong.Add($"try {failedTries + 1} came too early"); }
            _clock.Advance(TimeSpan.FromSeconds(1));
            string? saved = SharedLoginFolderTests.SavedRefreshToken();
            if (saved != account.Account.RefreshToken)
            {
                wrong.Add($"{Delays[failedTries]} seconds after {failedTries} failed tries the file still holds {saved}");
            }
            SharedLoginFolderTests.LogOut();
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // Another process holds the lock file while the timer runs, which must not hold back the answer to a status.
    [Fact]
    public async Task AHeldLockFileHoldsBackTheSaveAndNoStatusAnswerAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = _xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartAsync(account);
        await FailToSaveARenewalAsync(account);
        using (SharedLoginFolderTests.HoldLockFile())
        {
            Task timer = Task.Run(() => _clock.Advance(TimeSpan.FromSeconds(5)));
            Stopwatch asked = Stopwatch.StartNew();
            JsonElement status = await daemon.StatusAsync();
            await timer;

            // The save itself would wait 2 seconds for the lock file.
            Assert.True(asked.Elapsed < TimeSpan.FromSeconds(1), $"the status was answered after {asked.Elapsed}");
            Assert.True(ConnectedDaemon.Flag(status, "isLoggedIn"));
            Assert.Equal("o.1.1", SharedLoginFolderTests.SavedRefreshToken());
        }

        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    // The timer saves what a newer session left unsaved: that the access tokens were refused. The renewal the earlier
    // session sent is still on its way then, and its answer is the only login Microsoft accepts.
    [Fact]
    public async Task ALaterSaveLeavesRoomForARenewalThatIsStillOnItsWayAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager earlier = SharedLoginFolderTests.LoadWith(_xbox);
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = earlier.LoginAsync(interactive: false);
        XboxAccountManager session = SharedLoginFolderTests.LoadWith(_xbox);
        await using ConnectedDaemon daemon = await StartAsync(session);
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        Assert.NotNull(Record.Exception(() => { session.ExpireTokens(); }));
        SavedLoginOutlivesRefusedReadsTests.OpenFolder();

        _clock.Advance(TimeSpan.FromSeconds(60));
        answer.SetResult();
        _ = await Record.ExceptionAsync(() => renewal);

        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    // Passes with the released daemon too.
    [Fact]
    public async Task ARenewalThatCannotBeSavedIsSavedAtTheStopAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = _xbox.SignedInAccount();
        await using (await StartAsync(account))
        {
            await FailToSaveARenewalAsync(account);
            Assert.Equal("o.1.1", SharedLoginFolderTests.SavedRefreshToken());
        }

        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    private Task<ConnectedDaemon> StartAsync(XboxAccountManager account)
        => ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(port, account, _xbox, (_, _) => Task.CompletedTask, _clock));

    private async Task FailToSaveARenewalAsync(XboxAccountManager account)
    {
        SharedLoginFolderTests.RunOut(account);
        await _xbox.RenewUnsavedAsync(account);
    }
}

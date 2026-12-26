using XboxPrefill.Api;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A sign-in hangs for longer than the 8 seconds a log out waits for it. When it ends at last, it removes a login it may
/// have saved after the log out, and it leaves the login of a sign-in that began after the log out alone.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class LogOutGivesUpOnASignInTests : IDisposable
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(20);

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignInThatOutlivesTheLogOutKeepsOnlyANewerLoginAsync(bool signsInAgain)
    {
        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        await using var commands = new SocketCommandInterface(0);
        CacheStatusTests.LoginFailurePush.HeldLine hanging = CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands);
        CacheStatusTests.LoginFailurePush.HeldLine? newer = null;
        try
        {
            CommandResponse started = await commands.HandleCommandAsync(new CommandRequest { Id = "login", Type = "login" }, CancellationToken.None);
            Assert.True(started.Success, started.Error);
            await hanging.Entered.Task.WaitAsync(_limit);
            var hangingSignIn = (Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask");

            CommandResponse loggedOut = await commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);
            Assert.True(loggedOut.Success, loggedOut.Error);
            Assert.False(hangingSignIn.IsCompleted, "the log out waited until the sign-in ended, so the order proves nothing");
            Assert.False(File.Exists(AppConfig.AccountSettingsStorePath));

            if (signsInAgain)
            {
                newer = CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands);
                CommandResponse again = await commands.HandleCommandAsync(DaemonCommandTests.EncryptedAutoLogin(), CancellationToken.None);
                Assert.True(again.Success, again.Error);
                await newer.Entered.Task.WaitAsync(_limit);
            }
            // The login the newer sign-in saves, or without one a late save of the hanging sign-in.
            SavedLoginOutlivesRefusedReadsTests.SaveLogin();
            hanging.Gate.TrySetResult();
            await hangingSignIn.WaitAsync(_limit);

            Assert.Equal(signsInAgain, File.Exists(AppConfig.AccountSettingsStorePath));
            Assert.Equal(signsInAgain, File.Exists(Path.Combine(AppConfig.ConfigDir, "storage.key")));

            // Ends the newer sign-in before it asks Microsoft anything.
            await commands.HandleCommandAsync(new CommandRequest { Id = "cancel", Type = "cancel-login" }, CancellationToken.None);
        }
        finally
        {
            hanging.Gate.TrySetResult();
            newer?.Gate.TrySetResult();
            await ((Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask")).WaitAsync(_limit);
        }
    }
}

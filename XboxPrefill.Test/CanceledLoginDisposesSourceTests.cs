using System.Reflection;
using XboxPrefill.Api;

namespace XboxPrefill.Test;

[Collection("XboxAccountFile")]
public sealed class CanceledLoginDisposesSourceTests : IDisposable
{
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    [Fact]
    public async Task CancelInteractiveLoginDisposesCancellationSourceWithoutAnotherLoginAsync()
    {
        await VerifyDisposedAsync(new CommandRequest { Id = "login", Type = "login" });
    }

    [Fact]
    public async Task CancelAutoLoginDisposesCancellationSourceWithoutAnotherLoginAsync()
    {
        await VerifyDisposedAsync(DaemonCommandTests.EncryptedAutoLogin());
    }

    private static async Task VerifyDisposedAsync(CommandRequest signIn)
    {
        await using var commands = new SocketCommandInterface(0);
        CacheStatusTests.LoginFailurePush.HeldLine held = CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands);
        try
        {
            CommandResponse started = await commands.HandleCommandAsync(signIn, CancellationToken.None);
            Assert.True(started.Success, started.Error);
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var loginCts = (CancellationTokenSource)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginCts");
            var loginTask = (Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask");

            CommandResponse canceled = await commands.HandleCommandAsync(
                new CommandRequest { Id = "cancel", Type = "cancel-login" }, CancellationToken.None);
            Assert.True(canceled.Success, canceled.Error);
            held.Gate.TrySetResult();
            await loginTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Null(typeof(SocketCommandInterface)
                .GetField("_loginCts", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(commands));
            Assert.Throws<ObjectDisposedException>(loginCts.Cancel);
        }
        finally
        {
            held.Gate.TrySetResult();
        }
    }
}

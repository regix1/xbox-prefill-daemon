using XboxPrefill.Api;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A person cancels a sign-in that is still starting, clears the stored logins and signs in again. The canceled sign-in
/// can end at any point of that, and it must never take the new login with it. The Config folder is empty when a test
/// starts.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class NewLoginOutlivesACanceledSignInTests : IDisposable
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(20);

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    private enum CanceledSignInEnds
    {
        BeforeTheLogOut,
        BeforeTheNewSignIn,
        DuringTheNewSignIn,
        AfterTheNewSignIn
    }

    public void Dispose() => _emptyConfig.Dispose();

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ACanceledSignInThatEndsLateKeepsTheNewLoginAsync(string command)
    {
        var lost = new List<string>();
        foreach (CanceledSignInEnds ends in Enum.GetValues<CanceledSignInEnds>())
        {
            SavedLoginOutlivesRefusedReadsTests.SaveLogin();
            await using var commands = new SocketCommandInterface(0);
            CacheStatusTests.LoginFailurePush.HeldLine start = CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands);
            await SendAsync(commands, command == "login"
                ? new CommandRequest { Id = "first", Type = command }
                : DaemonCommandTests.EncryptedAutoLogin());
            await start.Entered.Task.WaitAsync(_limit);
            var canceledSignIn = (Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask");

            async Task EndCanceledSignInAsync(CanceledSignInEnds now)
            {
                if (ends != now) return;
                start.Gate.TrySetResult();
                await canceledSignIn.WaitAsync(_limit);
            }

            // The cancel may wait for the sign-in it cancels, so that sign-in can end while the cancel still runs.
            Task cancel = SendAsync(commands, new CommandRequest { Id = "cancel", Type = "cancel-login" });
            await EndCanceledSignInAsync(CanceledSignInEnds.BeforeTheLogOut);
            await cancel.WaitAsync(_limit);
            await SendAsync(commands, new CommandRequest { Id = "clear", Type = "logout" });
            await EndCanceledSignInAsync(CanceledSignInEnds.BeforeTheNewSignIn);

            // The daemon writes this line after it built the account manager and before the first request, so the new
            // sign-in gets a Microsoft of its own there and never uses the network.
            using var microsoft = new AccountRefreshTests.LoginHandler();
            CacheStatusTests.LoginFailurePush.HeldLine renewal =
                CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands, "Refreshing Xbox access token");
            await SendAsync(commands, DaemonCommandTests.EncryptedAutoLogin());
            await renewal.Entered.Task.WaitAsync(_limit);
            var newSignIn = (Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask");
            object api = SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_api");
            object manager = SavedLoginOutlivesRefusedReadsTests.PrivateField(api, "_xboxManager");
            object account = SavedLoginOutlivesRefusedReadsTests.PrivateField(manager, "_accountManager");
            SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(microsoft));
            renewal.Gate.TrySetResult();
            await microsoft.Entered.Task.WaitAsync(_limit);
            await EndCanceledSignInAsync(CanceledSignInEnds.DuringTheNewSignIn);
            microsoft.Release.TrySetResult();
            await newSignIn.WaitAsync(_limit);
            Assert.Equal("test-refresh", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);

            await EndCanceledSignInAsync(CanceledSignInEnds.AfterTheNewSignIn);

            string? saved = SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken;
            if (saved != "test-refresh")
            {
                lost.Add($"{ends}: a restart finds {(File.Exists(AppConfig.AccountSettingsStorePath) ? $"the login '{saved}'" : "no login file")}");
            }
        }

        Assert.True(lost.Count == 0,
            $"The new Xbox login was saved, and the end of the canceled sign-in ({command}) deleted it. {string.Join("; ", lost)}");
    }

    private static async Task SendAsync(SocketCommandInterface commands, CommandRequest request)
    {
        CommandResponse answer = await commands.HandleCommandAsync(request, CancellationToken.None);
        Assert.True(answer.Success, $"{request.Type}: {answer.Error}");
    }
}

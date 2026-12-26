using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Which login a container finds after a restart when an earlier sign-in or its renewal ends late. A log out leaves
/// none, a newer sign-in that saved its login keeps it, and a cancel does not lose a renewed login, because the refresh
/// token it was renewed with is spent. The Config folder is empty when a test starts.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class LateLoginSaveTests : IDisposable
{
    // The login SaveLogin saves, and the one a renewal by LoginHandler gives.
    private const string Saved = "saved-refresh-token";
    private const string Renewed = "test-refresh";

    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(20);

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    private enum Step
    {
        SlowSignInEnds,
        LogOut,
        Cancel,
        SecondSignInStarts,
        SecondSignInEnds
    }

    public void Dispose() => _emptyConfig.Dispose();

    // The slow sign-in of the saved login has no answer to ask for. One with a login of the app asks Microsoft, so only
    // the orders that end it before that are run.
    [Theory]
    [InlineData("login", 60)]
    [InlineData("provide-auto-login", 40)]
    public async Task ALateLoginNeverReplacesALogOutOrANewerLoginAsync(string command, int expectedOrders)
    {
        // The first order that ends in each wrong login.
        var wrong = new Dictionary<string, string>();
        int wrongOrders = 0;
        int orders = 0;
        foreach (Step[] order in Orders([], Enum.GetValues<Step>()))
        {
            bool slowEndsByItself = Array.IndexOf(order, Step.SlowSignInEnds)
                < Math.Min(Array.IndexOf(order, Step.LogOut), Array.IndexOf(order, Step.Cancel));
            if (Array.IndexOf(order, Step.SecondSignInStarts) > Array.IndexOf(order, Step.SecondSignInEnds)
                || (slowEndsByItself && command == "provide-auto-login"))
            {
                continue;
            }
            orders++;
            if (await FirstWrongLoginAsync(command, order) is (string result, string steps))
            {
                wrongOrders++;
                wrong.TryAdd(result, steps);
            }
        }

        Assert.Equal(expectedOrders, orders);
        Assert.True(wrongOrders == 0, $"In {wrongOrders} of {orders} orders a restart finds the wrong Xbox login:\n"
            + string.Join("\n", wrong.Select(found => $"{found.Key}, after {found.Value}")));
    }

    [Theory]
    [InlineData("cancel-login", true)]
    [InlineData("cancel-login", false)]
    [InlineData("logout", true)]
    [InlineData("logout", false)]
    public async Task ARenewalIsKeptAfterACancelAndForgottenAfterALogOutAsync(string command, bool renewalEndsFirst)
    {
        SavedLoginFileTests.LoadRunOut(Saved);
        await using var commands = new SocketCommandInterface(0);
        using var microsoft = new AccountRefreshTests.LoginHandler();
        Task signIn = await StartRenewalAsync(commands, new CommandRequest { Id = "login", Type = "login" }, microsoft);
        if (renewalEndsFirst)
        {
            microsoft.Release.TrySetResult();
            await signIn.WaitAsync(_limit);
            Assert.True((await SendAsync(commands, command)).Success);
        }
        else
        {
            Assert.True((await EndWhileMicrosoftAnswersAsync(commands, command, microsoft)).Success);
            await signIn.WaitAsync(_limit);
        }

        string? found = SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken;
        Assert.Equal(command == "logout" ? null : Renewed, found);
    }

    [Fact]
    public async Task ALogOutForgetsTheRenewedLoginInMemoryAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var xbox = new SavedLoginFileTests.RenewingXbox("forgotten-renewed");
        XboxAccountManager account = SavedLoginFileTests.LoadRunOut("forgotten-saved");
        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        byte[] olderFile = File.ReadAllBytes(AppConfig.AccountSettingsStorePath);
        byte[] olderKey = File.ReadAllBytes(keyPath);
        await SavedLoginFileTests.FailToSaveTheRenewalAsync(account, xbox);
        Assert.Equal("forgotten-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);

        await using var commands = new SocketCommandInterface(0);
        CommandResponse loggedOut = await SendAsync(commands, "logout");
        Assert.True(loggedOut.Success, loggedOut.Error);

        // A copy of the folder from before the renewal is put back while the container runs.
        File.WriteAllBytes(keyPath, olderKey);
        File.WriteAllBytes(AppConfig.AccountSettingsStorePath, olderFile);
        string? found = SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken;

        Assert.True(found == "forgotten-saved",
            $"The log out left the renewed login in memory: the container reads '{found}' from a file that holds 'forgotten-saved'");
    }

    private static IEnumerable<Step[]> Orders(Step[] done, Step[] left)
        => left.Length == 0
            ? [done]
            : left.SelectMany(next => Orders([.. done, next], left.Where(step => step != next).ToArray()));

    // Starts with a sign-in that stands still before it reads the saved login. Returns the first wrong login and the
    // steps that led to it.
    private static async Task<(string Result, string Steps)?> FirstWrongLoginAsync(string command, Step[] order)
    {
        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        await using var commands = new SocketCommandInterface(0);
        CacheStatusTests.LoginFailurePush.HeldLine slowStart = CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands);
        CommandResponse started = await commands.HandleCommandAsync(
            command == "login" ? new CommandRequest { Id = "slow", Type = command } : DaemonCommandTests.EncryptedAutoLogin(),
            CancellationToken.None);
        Assert.True(started.Success, started.Error);
        await slowStart.Entered.Task.WaitAsync(_limit);
        Task slowSignIn = LoginTask(commands);

        using var microsoft = new AccountRefreshTests.LoginHandler();
        Task? secondSignIn = null;
        // Null for no login.
        string? expected = Saved;
        try
        {
            foreach (Step step in order)
            {
                switch (step)
                {
                    case Step.SlowSignInEnds:
                        // The login a sign-in saves late. While a second one runs, the file could as well be its own.
                        if (expected is null && secondSignIn is null)
                        {
                            SavedLoginOutlivesRefusedReadsTests.SaveLogin();
                        }
                        slowStart.Gate.TrySetResult();
                        await slowSignIn.WaitAsync(_limit);
                        break;
                    case Step.LogOut:
                    case Step.Cancel:
                        string ending = step == Step.LogOut ? "logout" : "cancel-login";
                        CommandResponse ended = secondSignIn is not null
                            ? await EndWhileMicrosoftAnswersAsync(commands, ending, microsoft)
                            : await EndSlowSignInAsync(commands, ending, slowSignIn);
                        Assert.True(ended.Success, ended.Error);
                        secondSignIn = null;
                        if (step == Step.LogOut)
                        {
                            expected = null;
                        }
                        break;
                    case Step.SecondSignInStarts:
                        CommandResponse status = await SendAsync(commands, "status");
                        if (!Assert.IsType<StatusData>(status.Data).IsLoggedIn && !(bool)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_isLoggingIn"))
                        {
                            secondSignIn = await StartRenewalAsync(commands, DaemonCommandTests.EncryptedAutoLogin(), microsoft);
                        }
                        else
                        {
                            Assert.True(expected is not null, $"no sign-in starts after the log out ({Name(order, step)})");
                        }
                        break;
                    case Step.SecondSignInEnds:
                        microsoft.Release.TrySetResult();
                        if (secondSignIn is not null)
                        {
                            await secondSignIn.WaitAsync(_limit);
                            (expected, secondSignIn) = (Renewed, null);
                        }
                        break;
                }

                string? found = SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken;
                if (found != expected)
                {
                    return ($"{step}: '{found ?? "no login"}' instead of '{expected ?? "no login"}'", Name(order, step));
                }
            }
            return null;
        }
        finally
        {
            // Nothing of this order may still save a login during the next one.
            slowStart.Gate.TrySetResult();
            microsoft.Release.TrySetResult();
            await Task.WhenAll(slowSignIn, LoginTask(commands)).WaitAsync(_limit);
        }
    }

    private static string Name(Step[] order, Step last)
        => string.Join(", ", order.TakeWhile(step => step != last).Append(last));

    // The daemon writes this line after it built the account manager and before the first request, so the sign-in gets a
    // Microsoft of its own there and never uses the network. Returns once Microsoft was asked.
    internal static async Task<Task> StartRenewalAsync(SocketCommandInterface commands, CommandRequest request, AccountRefreshTests.LoginHandler microsoft)
    {
        CacheStatusTests.LoginFailurePush.HeldLine renewal =
            CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands, "Refreshing Xbox access token");
        CommandResponse started = await commands.HandleCommandAsync(request, CancellationToken.None);
        Assert.True(started.Success, started.Error);
        await renewal.Entered.Task.WaitAsync(_limit);
        object api = SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_api");
        object manager = SavedLoginOutlivesRefusedReadsTests.PrivateField(api, "_xboxManager");
        object account = SavedLoginOutlivesRefusedReadsTests.PrivateField(manager, "_accountManager");
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(microsoft));
        renewal.Gate.TrySetResult();
        await microsoft.Entered.Task.WaitAsync(_limit);
        return LoginTask(commands);
    }

    // Microsoft answers right after the command canceled the sign-in, within the 5 seconds a renewal then still has. The
    // command itself can wait for that sign-in, so it runs beside the test.
    private static async Task<CommandResponse> EndWhileMicrosoftAnswersAsync(
        SocketCommandInterface commands, string command, AccountRefreshTests.LoginHandler microsoft)
    {
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signIn = (CancellationTokenSource)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginCts");
        using CancellationTokenRegistration registration = signIn.Token.Register(() => canceled.TrySetResult());
        Task<CommandResponse> ending = Task.Run(() => SendAsync(commands, command));
        await canceled.Task.WaitAsync(_limit);
        microsoft.Release.TrySetResult();
        return await ending.WaitAsync(_limit);
    }

    // A log out gives up on a sign-in that does not end within 8 seconds. That wait is over at once here.
    private static async Task<CommandResponse> EndSlowSignInAsync(SocketCommandInterface commands, string command, Task slowSignIn)
    {
        bool givesUp = ReferenceEquals(LoginTask(commands), slowSignIn) && !slowSignIn.IsCompleted;
        if (givesUp)
        {
            SelectedAppsEstimateTests.SetField(commands, "_loginTask", Task.CompletedTask);
        }
        CommandResponse ended = await SendAsync(commands, command).WaitAsync(_limit);
        if (givesUp)
        {
            SelectedAppsEstimateTests.SetField(commands, "_loginTask", slowSignIn);
        }
        return ended;
    }

    private static Task<CommandResponse> SendAsync(SocketCommandInterface commands, string command)
        => commands.HandleCommandAsync(new CommandRequest { Id = command, Type = command }, CancellationToken.None);

    private static Task LoginTask(SocketCommandInterface commands)
        => (Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask");
}

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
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

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task StopDuringHeldRenewalSavesTheNewLoginAsync(string command)
    {
        SavedLoginFileTests.LoadRunOut(Saved);
        await using var commands = new SocketCommandInterface(0);
        using var microsoft = new AccountRefreshTests.LoginHandler();
        CommandRequest request = command == "login"
            ? new CommandRequest { Id = "login", Type = "login" }
            : DaemonCommandTests.EncryptedAutoLogin();
        Task signIn = await StartRenewalAsync(commands, request, microsoft);

        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signInCts = (CancellationTokenSource)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginCts");
        using CancellationTokenRegistration registration = signInCts.Token.Register(() => canceled.TrySetResult());
        Task stop = commands.StopAsync();
        await canceled.Task.WaitAsync(_limit);
        Assert.False(stop.IsCompleted, "StopAsync returned before the held sign-in renewal finished.");

        microsoft.Release.TrySetResult();
        await stop.WaitAsync(_limit);
        Assert.True(signIn.IsCompleted, "StopAsync returned before the sign-in task completed.");
        await signIn.WaitAsync(_limit);

        string? found = SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken;
        Assert.Equal(Renewed, found);
    }

    [Fact]
    public async Task CancelOfAutoLoginDuringHeldRenewalSavesNothingEvenWhenStopFollowsAsync()
    {
        SavedLoginFileTests.LoadRunOut(Saved);
        await using var commands = new SocketCommandInterface(0);
        using var microsoft = new AccountRefreshTests.LoginHandler();
        Task signIn = await StartRenewalAsync(commands, DaemonCommandTests.EncryptedAutoLogin(), microsoft);

        var signInCts = (CancellationTokenSource)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginCts");
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration cancelRegistration = signInCts.Token.Register(() => canceled.TrySetResult());
        Task<CommandResponse> cancelTask = Task.Run(() => SendAsync(commands, "cancel-login"));
        await canceled.Task.WaitAsync(_limit);
        // HandleCancelLoginAsync blocks in ClearAccount until the renewal finishes; let cancel callbacks record user cancel before stop runs.
        await Task.Delay(50);

        var stopCts = (CancellationTokenSource)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_cts");
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration stopRegistration = stopCts.Token.Register(() => stopped.TrySetResult());
        Task stop = commands.StopAsync();
        await stopped.Task.WaitAsync(_limit);

        Assert.False(signIn.IsCompleted, "Sign-in ended before Microsoft answered the held renewal.");
        microsoft.Release.TrySetResult();
        CommandResponse cancelReply = await cancelTask.WaitAsync(_limit);
        Assert.True(cancelReply.Success, cancelReply.Error);
        await stop.WaitAsync(_limit);
        Assert.True(signIn.IsCompleted, "StopAsync returned before the sign-in task completed.");
        await signIn.WaitAsync(_limit);

        string? found = SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken;
        Assert.Equal(Saved, found);
    }

    [Fact]
    public async Task LogOutCutOffByStopDuringHeldPrefillRenewalLeavesNoLoginFileAsync()
    {
        XboxAccountManager account = SavedLoginFileTests.LoadRunOut(Saved);
        using var microsoft = new AccountRefreshTests.LoginHandler();
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(microsoft));
        var prefillCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protocol = new PrefillProtocol(1, "1");
        await using var commands = new SocketCommandInterface(0, protocol, async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => prefillCanceled.TrySetResult());
            await account.LoginAsync(interactive: false, token);
        });
        var owner = (OwnedOperationCoordinator)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_prefillOperation");
        try
        {
            CommandResponse started = await commands.HandleCommandAsync(ConcurrentPrefillTests.Start("renew", protocol), CancellationToken.None);
            Assert.True(started.Success, started.Error);
            await microsoft.Entered.Task.WaitAsync(_limit);

            using var logoutCancel = new CancellationTokenSource();
            Task<CommandResponse> logout = commands.HandleCommandAsync(
                new CommandRequest { Id = "logout", Type = "logout" },
                logoutCancel.Token);
            await prefillCanceled.Task.WaitAsync(_limit);

            // The client that asked is gone, and the log out goes on to its end all the same.
            await logoutCancel.CancelAsync();
            Assert.False(logout.IsCompleted, "The log out ended while the renewal was still held.");

            microsoft.Release.TrySetResult();
            CommandResponse loggedOut = await logout.WaitAsync(_limit);
            Assert.True(loggedOut.Success, loggedOut.Error);
            await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);

            Assert.False(File.Exists(AppConfig.AccountSettingsStorePath), "The late renewal wrote the login file back after logout.");
            Assert.False(SavedLoginOutlivesRefusedReadsTests.Load().HasRefreshToken);
        }
        finally
        {
            microsoft.Release.TrySetResult();
            lock (XboxAccountManager.StoreLock)
            {
                XboxAccountManager.ForgetSignIns();
            }
        }
    }

    [Fact]
    public async Task AnOrdinaryLogOutSendsNoAuthRequiredAsync()
    {
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        XboxAccountManager account = SavedLoginFileTests.LoadRunOut(Saved);
        using var microsoft = new AccountRefreshTests.LoginHandler();
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(microsoft));
        var prefillCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protocol = new PrefillProtocol(1, "1");
        int port = CacheStatusTests.GetUnusedTcpPort();
        await using var commands = new SocketCommandInterface(port, protocol, async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(() => prefillCanceled.TrySetResult());
            await account.LoginAsync(interactive: false, token);
        });
        try
        {
            await commands.StartAsync();
            object server = SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_socketServer");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(
                () => ((System.Collections.IDictionary)SavedLoginOutlivesRefusedReadsTests.PrivateField(server, "_clients")).Count == 1);

            CommandResponse started = await commands.HandleCommandAsync(ConcurrentPrefillTests.Start("renew", protocol), CancellationToken.None);
            Assert.True(started.Success, started.Error);
            await microsoft.Entered.Task.WaitAsync(_limit);

            Task<CommandResponse> logout = SendAsync(commands, "logout");
            await prefillCanceled.Task.WaitAsync(_limit);
            microsoft.Release.TrySetResult();
            CommandResponse loggedOut = await logout.WaitAsync(_limit);
            Assert.True(loggedOut.Success, loggedOut.Error);

            await CacheStatusTests.WriteCommandAsync(client.GetStream(), new CommandRequest { Id = "status-after", Type = "status" });
            var authStates = new List<string>();
            while (true)
            {
                using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(client.GetStream()).WaitAsync(_limit);
                if (frame.RootElement.TryGetProperty("type", out JsonElement type) && type.GetString() == "auth-state")
                {
                    authStates.Add(frame.RootElement.GetProperty("data").GetProperty("state").GetString() ?? string.Empty);
                }
                else if (frame.RootElement.TryGetProperty("id", out JsonElement id) && id.GetString() == "status-after")
                {
                    break;
                }
            }

            Assert.DoesNotContain("auth-required", authStates);
            Assert.False(File.Exists(AppConfig.AccountSettingsStorePath));
        }
        finally
        {
            microsoft.Release.TrySetResult();
            await commands.StopAsync();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
            lock (XboxAccountManager.StoreLock)
            {
                XboxAccountManager.ForgetSignIns();
            }
        }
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

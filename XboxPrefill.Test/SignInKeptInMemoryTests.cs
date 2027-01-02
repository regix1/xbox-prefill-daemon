using System.Text.Json;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Microsoft accepted a sign-in, and the container has no place to save its login. The person is signed in and can work,
/// the status says what is missing, and the login gets into the file later. What the file held before never signs in
/// instead.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class SignInKeptInMemoryTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private static readonly TimeSpan FirstTry = TimeSpan.FromSeconds(5);

    private readonly SharedLoginFolderTests.Container _outside = SharedLoginFolderTests.Container.Capture();
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly SharedLoginFolderTests.Container _other = new();
    private readonly SharedLoginFolderTests.Container _container = new();
    private readonly CacheStatusClock _clock = new(DateTimeOffset.UtcNow);
    private readonly bool _previousSkip = AppConfig.SkipDownloads;
    private string? _broken;

    public SignInKeptInMemoryTests()
    {
        // A test cannot serve the cache at port 80. The run finishes its game all the same.
        AppConfig.SkipDownloads = true;
        _container.Enter();
    }

    public void Dispose()
    {
        Repair();
        AppConfig.SkipDownloads = _previousSkip;
        _outside.Enter();
        SharedLoginFolderTests.OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // The place breaks after the sign-in has read the login file, while the person or Microsoft takes time to answer.
    [Theory]
    [InlineData("login", "folder")]
    [InlineData("login", "disk")]
    [InlineData("login", "key")]
    [InlineData("provide-auto-login", "folder")]
    [InlineData("provide-auto-login", "disk")]
    [InlineData("provide-auto-login", "key")]
    public async Task AnAcceptedSignInWorksAndIsSavedOnceThereIsAPlaceAsync(string command, string broken)
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using ConnectedDaemon daemon = await StartAsync();
        await SignInAsync(daemon, command, broken);
        JsonElement signedIn = await daemon.WaitForStateAsync("logged-in");
        JsonElement status = await daemon.StatusAsync();
        JsonElement games = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);
        AnswerTheCatalogOf(daemon);
        await daemon.StartRunAsync("OWNED");
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("OWNED") == null);
        JsonElement afterTheRun = await daemon.StatusAsync();
        Repair();

        Assert.Equal("login-not-saved", ConnectedDaemon.Text(signedIn, "reasonCode"));
        Assert.Null(ConnectedDaemon.Text(signedIn, "errorCode"));
        Assert.True(ConnectedDaemon.Flag(status, "isLoggedIn"), status.GetRawText());
        Assert.Equal("login-not-saved", ConnectedDaemon.Text(status, "loginSaveFailure"));
        ConnectedDaemon.AssertSuccess(games);
        Assert.Equal("completed", EndedRun(daemon).State);
        Assert.True(ConnectedDaemon.Flag(afterTheRun, "isLoggedIn"), afterTheRun.GetRawText());

        _clock.Advance(FirstTry);

        JsonElement saved = await daemon.StatusAsync();
        Assert.True(ConnectedDaemon.Flag(saved, "isLoggedIn"), saved.GetRawText());
        Assert.Null(ConnectedDaemon.Text(saved, "loginSaveFailure"));
        Assert.Equal(NewLogin(command), RestartedLogin());
    }

    // The folder works again, and the daemon stops before the next try of its timer.
    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task AStopSavesAnAcceptedSignInAsync(string command)
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using (ConnectedDaemon daemon = await StartAsync())
        {
            await SignInAsync(daemon, command, "folder");
            Repair();
            Assert.Equal("n.1.1", SharedLoginFolderTests.SavedRefreshToken());
        }

        Assert.Equal(NewLogin(command), RestartedLogin());
    }

    // The login is only in memory when the person signs out, so nothing may write it afterwards.
    [Fact]
    public async Task ALogOutEndsASignInThatIsOnlyInMemoryAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using (ConnectedDaemon daemon = await StartAsync())
        {
            await SignInAsync(daemon, "provide-auto-login", "folder");
            Repair();
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync("logout").WaitAsync(ConnectedDaemon.Limit));

            JsonElement status = await daemon.StatusAsync();
            Assert.False(ConnectedDaemon.Flag(status, "isLoggedIn"), status.GetRawText());
            Assert.Null(ConnectedDaemon.Text(status, "loginSaveFailure"));
            _clock.Advance(TimeSpan.FromSeconds(60));
            Assert.False(File.Exists(AccountPath), "the save timer wrote the signed-out login");
        }

        Assert.False(File.Exists(AccountPath), "the stop wrote the signed-out login");
        Assert.Null(RestartedLogin());
    }

    // Passes with the released daemon too: a person who cancels is not signed in, with or without a place for the login.
    [Fact]
    public async Task ACancelStillEndsASignInWithoutAPlaceForItsLoginAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using (ConnectedDaemon daemon = await StartAsync())
        {
            TaskCompletionSource answer = _xbox.HoldNext();
            string handedOver = _xbox.Handover("n");
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync(
                ConnectedDaemon.SignInRequest("provide-auto-login", handedOver)).WaitAsync(ConnectedDaemon.Limit));
            await ConcurrentPrefillTests.WaitUntilAsync(() => _xbox.Sent.Count == 1);
            Break("folder");
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync("cancel-login").WaitAsync(ConnectedDaemon.Limit));
            answer.TrySetResult();
            Repair();

            JsonElement status = await daemon.StatusAsync();
            Assert.False(ConnectedDaemon.Flag(status, "isLoggedIn"), status.GetRawText());
            Assert.DoesNotContain("logged-in", daemon.States);
            _clock.Advance(TimeSpan.FromSeconds(60));
        }

        Assert.False(File.Exists(AccountPath), "the canceled sign-in was saved");
    }

    // The access tokens run out before there is a place, so the login is renewed without one.
    [Fact]
    public async Task ASignInOnlyInMemoryIsRenewedWhileTheFolderStillRefusesAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        await SignInUnsavedAsync(account, "n");
        await using ConnectedDaemon daemon = await StartAsync(account);
        SharedLoginFolderTests.RunOut(account);
        Break("folder");
        JsonElement games = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);
        JsonElement status = await daemon.StatusAsync();
        Repair();

        ConnectedDaemon.AssertSuccess(games);
        Assert.Equal(["n.1.1", "n.1.2"], _xbox.Sent);
        Assert.Contains(_xbox.Reads, read => read.Authorization == SharedLoginFolderTests.XboxAccounts.TitleHeader("n.1.3"));
        Assert.Equal("login-not-saved", ConnectedDaemon.Text(status, "loginSaveFailure"));

        _clock.Advance(FirstTry);

        Assert.Null(ConnectedDaemon.Text(await daemon.StatusAsync(), "loginSaveFailure"));
        Assert.Equal("n.1.3", RestartedLogin());
    }

    // A request ends the sign-in. Either only its access token is refused, and the next sign-in goes on with the login in
    // memory, or the login itself, by Microsoft or by Xbox Live. LANCache Manager must not replace the container while the
    // login is still good.
    [Theory]
    [InlineData("the access token", "login-not-saved")]
    [InlineData("the login", null)]
    [InlineData("the account", null)]
    public async Task ADaemonThatSignedOutNamesTheLoginItStillKeepsAsync(string refused, string? expected)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        await SignInUnsavedAsync(account, "n");
        await using ConnectedDaemon daemon = await StartAsync(account);
        if (refused == "the access token")
        {
            _xbox.RefusedAccess = SharedLoginFolderTests.XboxAccounts.TitleAccess("n.1.2");
            _xbox.RefuseNow.SetResult();
        }
        else
        {
            SharedLoginFolderTests.RunOut(account);
            if (refused == "the login") { _xbox.Spend("n.1.2"); }
            else { _xbox.RefusedAccount = "n"; }
        }
        Break("folder");
        await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);
        JsonElement signedOut = await daemon.WaitForStateAsync("auth-required");
        JsonElement status = await daemon.StatusAsync();
        Repair();

        Assert.Equal(expected, ConnectedDaemon.Text(signedOut, "loginSaveFailure"));
        Assert.False(ConnectedDaemon.Flag(status, "isLoggedIn"), status.GetRawText());
        Assert.Equal(expected, ConnectedDaemon.Text(status, "loginSaveFailure"));
    }

    // The file holds an earlier login. A refused key still allows the delete of the file, and a refused folder does not.
    [Theory]
    [InlineData("another account", "key", "login-not-saved", false)]
    [InlineData("another account", "folder", "earlier-login-kept", true)]
    [InlineData("the same account", "key", "login-not-saved", true)]
    [InlineData("the same account", "folder", "login-not-saved", true)]
    [InlineData("no account", "key", null, true)]
    [InlineData("no account", "folder", null, true)]
    public async Task OnlyTheLoginOfAnotherAccountIsDeletedAsync(string inTheFile, string refused, string? failure, bool stays)
    {
        if (OperatingSystem.IsWindows()) { return; }

        TokenStorageEncryption.Encrypt("makes the key");
        _xbox.SaveLogin(inTheFile == "the same account" ? "n" : "o", TimeSpan.FromHours(-1));
        string earlier = SharedLoginFolderTests.SavedRefreshToken()!;
        if (inTheFile == "no account")
        {
            XboxAccount account = SharedLoginFolderTests.SavedAccount()!;
            account.Xuid = null;
            File.WriteAllText(AccountPath, JsonSerializer.Serialize(account, SerializationContext.Default.XboxAccount));
        }

        await using ConnectedDaemon daemon = await StartAsync();
        if (refused == "key") { Break("saved key"); }
        else { _xbox.Answering = BreakOnce(refused); }
        await SendTheLoginOfTheManagerAsync(daemon);
        JsonElement status = await daemon.StatusAsync();
        Repair();

        string? named = ConnectedDaemon.Text(status, "loginSaveFailure");
        Assert.NotNull(named);
        if (failure != null) { Assert.Equal(failure, named); }
        Assert.Equal(stays ? earlier : null, RestartedLogin());
    }

    // The earlier login could not be deleted, and another container goes on with it. This one stays with its own account.
    [Fact]
    public async Task ARenewalOfTheKeptLoginInTheOtherContainerChangesNothingHereAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        await SignInUnsavedAsync(account, "n");
        await using (ConnectedDaemon daemon = await StartAsync(account))
        {
            _other.Enter();
            await SharedLoginFolderTests.LoadWith(_xbox).LoginAsync(interactive: false);
            _container.Enter();
            Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());

            _clock.Advance(TimeSpan.FromSeconds(60));

            JsonElement status = await daemon.StatusAsync();
            Assert.True(ConnectedDaemon.Flag(status, "isLoggedIn"), status.GetRawText());
            Assert.Equal("earlier-login-kept", ConnectedDaemon.Text(status, "loginSaveFailure"));
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit));
            Assert.Contains(_xbox.Reads, read => read.Authorization == SharedLoginFolderTests.XboxAccounts.TitleHeader("n.2.2"));
        }

        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    // The session before the sign-in had sent a renewal, and Microsoft answers it after the sign-in.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateRenewalOfTheEarlierSessionLeavesTheSignInAsync(bool stillRefused)
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager earlier = SharedLoginFolderTests.LoadWith(_xbox);
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = earlier.LoginAsync(interactive: false);
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        await SignInUnsavedAsync(account, "n");
        await using ConnectedDaemon daemon = await StartAsync(account);
        string? before = ConnectedDaemon.Text(await daemon.StatusAsync(), "loginSaveFailure");

        if (stillRefused) { Break("folder"); }
        answer.SetResult();
        _ = await Record.ExceptionAsync(() => renewal);
        Repair();

        Assert.NotNull(before);
        Assert.Equal(before, ConnectedDaemon.Text(await daemon.StatusAsync(), "loginSaveFailure"));
        Assert.Equal("n.2.2", SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken);
    }

    // A newer session only notes that its access tokens were refused, in the file or in memory. The renewal the earlier
    // session sent is answered after that, and its login is the only one Microsoft still accepts.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANoteOfANewerSessionLeavesRoomForTheRenewalOfTheEarlierOneAsync(bool noteIsSaved)
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager earlier = SharedLoginFolderTests.LoadWith(_xbox);
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = earlier.LoginAsync(interactive: false);
        XboxAccountManager newer = SharedLoginFolderTests.LoadWith(_xbox);
        if (!noteIsSaved) { Break("folder"); }
        _ = Record.Exception(() => { newer.ExpireTokens(); });
        Repair();

        answer.SetResult();
        _ = await Record.ExceptionAsync(() => renewal);

        Assert.Equal("o.1.2", RestartedLogin());
    }

    // Passes with the released daemon too: a renewal that could not be saved is written by the next try.
    [Theory]
    [InlineData("timer")]
    [InlineData("stop")]
    public async Task ARenewalOnlyInMemoryIsWrittenByTheNextTryAsync(string next)
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        await _xbox.RenewUnsavedAsync(account);
        await using (await StartAsync(account))
        {
            Assert.Equal("o.1.1", SharedLoginFolderTests.SavedRefreshToken());
            if (next == "timer")
            {
                _clock.Advance(TimeSpan.FromSeconds(60));
                Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
            }
        }

        Assert.Equal("o.1.2", RestartedLogin());
    }

    // The file or its key is damaged while this session holds a good login. A second session that looks at the file
    // leaves it there, because a missing file means that somebody signed out.
    [Theory]
    [InlineData("the login is cut off")]
    [InlineData("the login is empty")]
    [InlineData("the key is another one")]
    [InlineData("the key is gone")]
    public async Task ARenewalIsSavedOverADamagedLoginAsync(string damage)
    {
        XboxAccountManager account = _xbox.SignedInAccount();
        Damage(damage);
        byte[] damaged = File.ReadAllBytes(AccountPath);
        Assert.Null(SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken);
        Assert.True(File.Exists(AccountPath), "a second session deleted the damaged login file");
        Assert.Equal(damaged, File.ReadAllBytes(AccountPath));

        SharedLoginFolderTests.RunOut(account);
        await account.LoginAsync(interactive: false);

        Assert.Equal("o.1.2", RestartedLogin());
    }

    // The file was damaged at the sign-in. Its key can come back before the next try, and the file is the same one then.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASignInOnlyInMemoryIsSavedOverADamagedLoginAsync(bool readableAgain)
    {
        if (OperatingSystem.IsWindows()) { return; }

        _ = _xbox.SignedInAccount();
        string key = File.ReadAllText(KeyPath);
        Damage("the key is another one");
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        Assert.Null(account.Account?.RefreshToken);
        await SignInUnsavedAsync(account, "n");
        if (readableAgain)
        {
            File.WriteAllText(KeyPath, key);
            Assert.Equal("o.1.1", SharedLoginFolderTests.SavedRefreshToken());
        }
        await using ConnectedDaemon daemon = await StartAsync(account);
        Assert.NotNull(ConnectedDaemon.Text(await daemon.StatusAsync(), "loginSaveFailure"));

        _clock.Advance(FirstTry);

        Assert.Null(ConnectedDaemon.Text(await daemon.StatusAsync(), "loginSaveFailure"));
        Assert.Equal("n.2.2", RestartedLogin());
    }

    private Task<ConnectedDaemon> StartAsync() => ConnectedDaemon.StartAsync(_xbox, port => new SocketCommandInterface(port, _clock));

    private Task<ConnectedDaemon> StartAsync(XboxAccountManager account)
        => ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(
            port, account, _xbox, (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken), _clock));

    // Signs in through the socket. The file holds an earlier login of the account, which Microsoft no longer accepts, so
    // a login asks for a code.
    private async Task SignInAsync(ConnectedDaemon daemon, string command, string part)
    {
        _xbox.SaveLogin("n", TimeSpan.FromHours(-1));
        _xbox.Spend("n.1.1");
        if (command == "provide-auto-login")
        {
            _xbox.Answering = BreakOnce(part);
            await SendTheLoginOfTheManagerAsync(daemon);
            return;
        }

        ConnectedDaemon.AssertSuccess(await daemon.SendAsync(command).WaitAsync(ConnectedDaemon.Limit));
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.AskedForACode);
        Break(part);
        _xbox.CodeAccount = "n";
        await AssertSignedInAsync(daemon);
    }

    private async Task SendTheLoginOfTheManagerAsync(ConnectedDaemon daemon)
    {
        CommandRequest request = ConnectedDaemon.SignInRequest("provide-auto-login", _xbox.Handover("n"));
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync(request).WaitAsync(ConnectedDaemon.Limit));
        await AssertSignedInAsync(daemon);
    }

    private static async Task AssertSignedInAsync(ConnectedDaemon daemon)
    {
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.States.Length > 0);
        Assert.True(daemon.States[0] == "logged-in", $"Microsoft accepted the sign-in, and the daemon answered {daemon.States[0]}");
    }

    // A login of the manager is renewed before it is used, and a code brings a new one.
    private static string NewLogin(string command) => command == "login" ? "n.2.1" : "n.2.2";

    // The catalog is read without a login, by a client of its own.
    private void AnswerTheCatalogOf(ConnectedDaemon daemon)
    {
        object manager = SavedLoginOutlivesRefusedReadsTests.PrivateField(
            SavedLoginOutlivesRefusedReadsTests.PrivateField(daemon.Commands, "_api"), "_xboxManager");
        object clients = SavedLoginOutlivesRefusedReadsTests.PrivateField(manager, "_httpClientFactory");
        typeof(HttpClientFactory).GetField(nameof(HttpClientFactory.AnonymousClient))!.SetValue(clients, new HttpClient(_xbox, disposeHandler: false));
    }

    private static RunSnapshot EndedRun(ConnectedDaemon daemon)
        => ((OwnedOperationCoordinator)SavedLoginOutlivesRefusedReadsTests.PrivateField(daemon.Commands, "_prefillOperation")).GetOperation("OWNED")!;

    private async Task SignInUnsavedAsync(XboxAccountManager account, string name)
    {
        Exception? refusal = await Record.ExceptionAsync(() => _xbox.SignInUnsavedAsync(account, name));
        Assert.True(refusal is null, $"Microsoft accepted the sign-in, and it ended with {refusal?.GetType().Name}: {refusal?.Message}");
    }

    private Action BreakOnce(string part) => () =>
    {
        _xbox.Answering = null;
        Break(part);
    };

    private void Break(string part)
    {
        switch (part)
        {
            case "folder":
                SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
                break;
            case "disk":
                XboxAccountManager.BeforeReplace = () => throw new IOException("No space left on device");
                break;
            case "key":
                // The key file can be neither found nor made.
                File.Delete(KeyPath);
                File.CreateSymbolicLink(KeyPath, Path.Combine(AppConfig.ConfigDir, "no-such-folder", "storage.key"));
                break;
            case "saved key":
                SavedLoginOutlivesRefusedReadsTests.RefuseKey();
                break;
        }
        _broken = part;
    }

    private void Repair()
    {
        string? part = _broken;
        _broken = null;
        switch (part)
        {
            case "folder":
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
                break;
            case "disk":
                XboxAccountManager.BeforeReplace = null;
                break;
            case "key":
                File.Delete(KeyPath);
                break;
            case "saved key":
                SavedLoginOutlivesRefusedReadsTests.OpenKey();
                break;
        }
    }

    private static void Damage(string damage)
    {
        switch (damage)
        {
            case "the login is cut off":
                string text = File.ReadAllText(AccountPath);
                File.WriteAllText(AccountPath, text[..(text.Length / 2)]);
                break;
            case "the login is empty":
                File.WriteAllText(AccountPath, "");
                break;
            case "the key is another one":
                File.WriteAllText(KeyPath, Convert.ToBase64String(new byte[32]));
                break;
            case "the key is gone":
                File.Delete(KeyPath);
                break;
        }
    }

    private string? RestartedLogin()
    {
        _container.Restart();
        return SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken;
    }
}

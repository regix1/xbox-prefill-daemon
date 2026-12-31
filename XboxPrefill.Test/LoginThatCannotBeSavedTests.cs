using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Microsoft accepted a login, and the Config folder does not take it. The person stays signed in, the daemon says that
/// the login is only in memory, and it is saved as soon as that works. A login of another account must not come back.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class LoginThatCannotBeSavedTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");

    private readonly SharedLoginFolderTests.Container _outside = SharedLoginFolderTests.Container.Capture();
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly SharedLoginFolderTests.Container _container = new();
    private readonly CacheStatusClock _clock = new(DateTimeOffset.UtcNow);
    // What a run of the daemon does.
    private Func<CancellationToken, Task> _run = _ => Task.CompletedTask;

    public LoginThatCannotBeSavedTests() => _container.Enter();

    public void Dispose()
    {
        XboxAccountManager.BeforeReplace = null;
        _outside.Enter();
        SharedLoginFolderTests.OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // The folder is broken after the sign-in has read the login file, while the person or Microsoft takes time to answer.
    [Theory]
    [InlineData("login", "folder")]
    [InlineData("login", "disk")]
    [InlineData("login", "key")]
    [InlineData("provide-auto-login", "folder")]
    [InlineData("provide-auto-login", "disk")]
    [InlineData("provide-auto-login", "key")]
    public async Task ASignInWhoseLoginCannotBeSavedSucceedsAndIsSavedLaterAsync(string command, string broken)
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using ConnectedDaemon daemon = await StartAsync();
        await SignInWhileBrokenAsync(daemon, command, broken);
        string? prefilledWith;
        JsonElement status;
        try
        {
            JsonElement signedIn = await daemon.WaitForStateAsync("logged-in");
            Assert.Equal("login-not-saved", ConnectedDaemon.Text(signedIn, "reasonCode"));
            Assert.Null(ConnectedDaemon.Text(signedIn, "errorCode"));
            status = await daemon.StatusAsync();
            prefilledWith = await PrefillAsync(daemon);
        }
        finally
        {
            Repair(broken);
        }

        Assert.True(ConnectedDaemon.Flag(status, "isLoggedIn"));
        Assert.Equal("login-not-saved", ConnectedDaemon.Text(status, "loginSaveFailure"));
        // A code brings a new sign-in, and a login of the manager is renewed first.
        string refreshToken = command == "login" ? "n.2.1" : "n.2.2";
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader(refreshToken), prefilledWith);

        _clock.Advance(TimeSpan.FromSeconds(5));

        Assert.Null(ConnectedDaemon.Text(await daemon.StatusAsync(), "loginSaveFailure"));
        Assert.Equal(refreshToken, RestartedLogin());
    }

    // The login that was not saved stays in memory for the next sign-in, and still the daemon is not signed in.
    [Theory]
    [InlineData("refused account")]
    [InlineData("logout")]
    public async Task ADaemonThatIsNotSignedInNamesNoUnsavedLoginAsync(string ending)
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using ConnectedDaemon daemon = await StartAsync();
        await SignInWhileBrokenAsync(daemon, "provide-auto-login", "disk");
        await daemon.WaitForStateAsync("logged-in");
        Assert.Equal("login-not-saved", ConnectedDaemon.Text(await daemon.StatusAsync(), "loginSaveFailure"));

        if (ending == "logout")
        {
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync("logout").WaitAsync(ConnectedDaemon.Limit));
        }
        else
        {
            _xbox.RefusedAccess = SharedLoginFolderTests.XboxAccounts.TitleAccess("n.2.2");
            _xbox.RefuseNow.SetResult();
            JsonElement refused = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);
            Assert.Equal("auth-lost", ConnectedDaemon.Text(refused, "errorCode"));
        }

        JsonElement status = await daemon.StatusAsync();
        Assert.False(ConnectedDaemon.Flag(status, "isLoggedIn"));
        Assert.Null(ConnectedDaemon.Text(status, "loginSaveFailure"));
    }

    [Fact]
    public async Task AnUnsavedLoginIsRenewedInAFolderThatStillRefusesAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        await _xbox.SignInUnsavedAsync(account, "n");
        SharedLoginFolderTests.RunOut(account);

        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            await account.LoginAsync(interactive: false);
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        Assert.Equal(["n.1.1", "n.1.2"], _xbox.Sent);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader("n.1.3"), account.TitleHubAuthorizationHeader);
        Assert.Equal("login-not-saved", XboxAccountManager.LoginSaveFailure);
        Assert.Equal("n.1.3", SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken);
        Assert.True(XboxAccountManager.SaveUnsavedRenewal());
        Assert.Null(XboxAccountManager.LoginSaveFailure);
        Assert.Equal("n.1.3", RestartedLogin());
    }

    // A refused key refuses every save and allows the delete. The file is in its plain form, so its account can be told.
    [Theory]
    [InlineData("n", null)]
    [InlineData("o", "o.1.1")]
    public async Task TheLoginOfAnotherAccountIsDeletedWhenTheNewOneCannotBeSavedAsync(string account, string? afterARestart)
    {
        if (OperatingSystem.IsWindows()) { return; }

        TokenStorageEncryption.Encrypt("makes the key");
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        SavedLoginOutlivesRefusedReadsTests.RefuseKey();
        string? code;
        string? inMemory;
        try
        {
            XboxAccountManager session = SharedLoginFolderTests.LoadWith(_xbox);
            Assert.Equal("o.1.1", session.Account?.RefreshToken);
            await session.ImportAndLoginAsync(_xbox.Handover(account), "");
            code = XboxAccountManager.LoginSaveFailure;
            inMemory = SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken;
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenKey();
        }

        Assert.Equal("login-not-saved", code);
        Assert.Equal($"{account}.2.2", inMemory);
        Assert.Equal(afterARestart, RestartedLogin());
    }

    // The saved account is renewed and Xbox Live refuses it, so a code brings another account in the same sign-in. The
    // folder takes the renewal and not the new login.
    [Fact]
    public async Task TheLoginOfARefusedAccountIsDeletedWhenTheOneOfTheCodeCannotBeSavedAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager session = SharedLoginFolderTests.LoadWith(_xbox);
        _xbox.RefusedAccount = "o";
        _xbox.CodeAccount = "n";
        _xbox.Answering = () =>
        {
            if (_xbox.CodeEntered) { XboxAccountManager.BeforeReplace = () => throw new IOException("No space left on device"); }
        };

        await session.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(["o.1.1"], _xbox.Sent);
        Assert.Equal("n.2.1", session.Account.RefreshToken);
        Assert.Equal("login-not-saved", XboxAccountManager.LoginSaveFailure);
        Assert.Null(RestartedLogin());
    }

    // The folder refuses the delete, or the account in the file cannot be told because its key is refused.
    [Theory]
    [InlineData("folder")]
    [InlineData("key")]
    public async Task TheLoginOfAnotherAccountThatStaysIsNamedAsync(string refused)
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager session = SharedLoginFolderTests.LoadWith(_xbox);
        _xbox.Answering = refused == "folder" ? SavedLoginOutlivesRefusedReadsTests.RefuseFolder : SavedLoginOutlivesRefusedReadsTests.RefuseKey;
        string? code;
        try
        {
            await session.ImportAndLoginAsync(_xbox.Handover("n"), "");
            code = XboxAccountManager.LoginSaveFailure;
        }
        finally
        {
            _xbox.Answering = null;
            if (refused == "folder") { SavedLoginOutlivesRefusedReadsTests.OpenFolder(); }
            else { SavedLoginOutlivesRefusedReadsTests.OpenKey(); }
        }

        Assert.Equal("earlier-login-kept", code);
        Assert.Equal("o.1.1", SharedLoginFolderTests.SavedRefreshToken());
        Assert.Equal("n.2.2", SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken);
        Assert.True(XboxAccountManager.SaveUnsavedRenewal());
        Assert.Null(XboxAccountManager.LoginSaveFailure);
        Assert.Equal("n.2.2", RestartedLogin());
    }

    // The file holds the login of o. An account signs in and is not saved, and Xbox Live refuses that session. The folder
    // still cannot be read when the next account signs in, so only what was read before says whose login stays.
    [Theory]
    [InlineData("o", "login-not-saved", "n", "earlier-login-kept")]
    [InlineData("n", "earlier-login-kept", "o", "login-not-saved")]
    public async Task ASecondUnsavedSignInNamesTheLoginThatStaysAsync(string first, string firstCode, string second, string secondCode)
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager session = SharedLoginFolderTests.LoadWith(_xbox);
        _xbox.Answering = SavedLoginOutlivesRefusedReadsTests.RefuseFolder;
        string? afterTheFirst;
        string? afterTheSecond;
        try
        {
            await session.ImportAndLoginAsync(_xbox.Handover(first), "");
            _xbox.Answering = null;
            afterTheFirst = XboxAccountManager.LoginSaveFailure;
            Assert.ThrowsAny<IOException>(() => session.ExpireTokens(session.TitleHubAuthorizationHeader));

            await SharedLoginFolderTests.LoadWith(_xbox).ImportAndLoginAsync(_xbox.Handover(second), "");
            afterTheSecond = XboxAccountManager.LoginSaveFailure;
        }
        finally
        {
            _xbox.Answering = null;
            SharedLoginFolderTests.OpenRefusedFolder();
        }

        Assert.Equal(firstCode, afterTheFirst);
        Assert.Equal(secondCode, afterTheSecond);
        Assert.Equal("o.1.1", RestartedLogin());
    }

    // The disk fills up after the space was reserved, and only the reserved file meets it.
    [Fact]
    public async Task ARenewalWhoseReservedFileCannotBeWrittenIsSavedInANewFileAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        _xbox.Answering = FillTheDiskUnderTheReservedFile;

        await account.LoginAsync(interactive: false);

        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.tmp"));
    }

    [Fact]
    public async Task AnUnsavedLoginIsTriedAgainAfterGrowingDelaysAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await RenewUnsavedAsync();
        await using ConnectedDaemon daemon = await StartAsync();
        int tries = 0;
        XboxAccountManager.BeforeReplace = () =>
        {
            tries++;
            throw new IOException("No space left on device");
        };

        foreach (int seconds in new[] { 5, 10, 20, 40, 60, 60 })
        {
            int before = tries;
            _clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            Assert.Equal(before, tries);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(before + 1, tries);
        }

        XboxAccountManager.BeforeReplace = null;
        _clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    [Fact]
    public async Task AStatusAnswerDoesNotWaitForASaveThatCannotHaveTheLockFileAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await RenewUnsavedAsync();
        await using ConnectedDaemon daemon = await StartAsync();

        using (HoldLockFile())
        {
            Stopwatch answered = Stopwatch.StartNew();
            Task timer = Task.Run(() => _clock.Advance(TimeSpan.FromSeconds(5)));
            await daemon.StatusAsync();
            await timer;
            Assert.True(answered.ElapsedMilliseconds < 500, $"the timer and the status took {answered.ElapsedMilliseconds} ms");
        }
        Assert.Equal("o.1.1", SharedLoginFolderTests.SavedRefreshToken());

        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    // The process ends after the stop, so that save has no later try.
    [Fact]
    public async Task TheLastSaveOfAStopWaitsForTheLockFileAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await RenewUnsavedAsync();
        await using ConnectedDaemon daemon = await StartAsync();
        Task released;
        await using (FileStream held = HoldLockFile())
        {
            released = Task.Delay(1000).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
            await daemon.Commands.StopAsync();
            await released;
        }

        Assert.Equal("o.1.2", RestartedLogin());
    }

    // The renewal of the login in the file is only in memory.
    private async Task RenewUnsavedAsync()
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        _xbox.Answering = SavedLoginOutlivesRefusedReadsTests.RefuseFolder;
        await Assert.ThrowsAnyAsync<IOException>(() => account.LoginAsync(interactive: false));
        _xbox.Answering = null;
        SavedLoginOutlivesRefusedReadsTests.OpenFolder();
    }

    private static FileStream HoldLockFile() => new(AccountPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    // A daemon that is not signed in. A runs asks for the login the way a prefill does.
    private Task<ConnectedDaemon> StartAsync() => ConnectedDaemon.StartAsync(_xbox, port =>
    {
        var commands = new SocketCommandInterface(port, new PrefillProtocol(1, "1"), (_, cancellationToken) => _run(cancellationToken), _clock);
        SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", false);
        return commands;
    });

    // The file holds an older login of the same account, which Microsoft no longer accepts.
    private async Task SignInWhileBrokenAsync(ConnectedDaemon daemon, string command, string broken)
    {
        _xbox.SaveLogin("n", TimeSpan.FromHours(-1));
        _xbox.Spend("n.1.1");
        if (command == "login")
        {
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync(command).WaitAsync(ConnectedDaemon.Limit));
            await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.AskedForACode);
            Break(broken);
            _xbox.CodeAccount = "n";
        }
        else
        {
            _xbox.Answering = () => Break(broken);
            CommandRequest request = ConnectedDaemon.SignInRequest(command, _xbox.Handover("n"));
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync(request).WaitAsync(ConnectedDaemon.Limit));
        }
    }

    private static void Break(string part)
    {
        switch (part)
        {
            case "folder":
                SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
                break;
            case "disk":
                // The file a new sign-in writes has a random name, so no link to a full device can stand there.
                XboxAccountManager.BeforeReplace = () => throw new IOException("No space left on device");
                break;
            case "key":
                File.Delete(KeyPath);
                File.CreateSymbolicLink(KeyPath, Path.Combine(AppConfig.ConfigDir, "missing-folder", "storage.key"));
                break;
        }
    }

    private static void Repair(string part)
    {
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
        }
    }

    // A run that asks for a client with a good login. Returns the authorization it would send.
    private async Task<string?> PrefillAsync(ConnectedDaemon daemon)
    {
        object manager = SavedLoginOutlivesRefusedReadsTests.PrivateField(
            SavedLoginOutlivesRefusedReadsTests.PrivateField(daemon.Commands, "_api"), "_xboxManager");
        var clients = (HttpClientFactory)SavedLoginOutlivesRefusedReadsTests.PrivateField(manager, "_httpClientFactory");
        string? authorization = null;
        _run = async cancellationToken =>
        {
            await clients.GetHttpClientAsync(cancellationToken);
            authorization = clients.AccountManager.TitleHubAuthorizationHeader;
        };
        await daemon.StartRunAsync("works");
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("works") == null);
        return authorization;
    }

    // Puts a full device under the open reserved file: its handle stays good, and every write through it fails.
    private static void FillTheDiskUnderTheReservedFile()
    {
        using FileStream full = File.OpenWrite("/dev/full");
        string open = Assert.Single(Directory.GetFileSystemEntries("/proc/self/fd"),
            descriptor => new FileInfo(descriptor).LinkTarget?.EndsWith(".reserved", StringComparison.Ordinal) == true);
        int reserved = int.Parse(Path.GetFileName(open), CultureInfo.InvariantCulture);
        Assert.Equal(reserved, dup2((int)full.SafeFileHandle.DangerousGetHandle(), reserved));
    }

    [DllImport("libc")]
    private static extern int dup2(int descriptor, int replaced);

    private string? RestartedLogin()
    {
        _container.Restart();
        return SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken;
    }
}

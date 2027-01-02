using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Models.Exceptions;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Two containers with one login folder, and a Microsoft that accepts each refresh token once. A login is named
/// account.sign-in.version, so "o.1.2" is the first renewal of the first sign-in, of account o.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class SharedLoginFolderTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private static readonly string LockPath = AccountPath + ".lock";

    private readonly Container _outside = Container.Capture();
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly XboxAccounts _xbox = new();
    private readonly Container _a = new();
    private readonly Container _b = new();

    public SharedLoginFolderTests() => _a.Enter();

    public void Dispose()
    {
        XboxAccountManager.BeforeReplace = null;
        _outside.Enter();
        OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    [Theory]
    [InlineData("file")]
    [InlineData("key")]
    public async Task ARenewalAnsweredAfterTheFileWasDamagedIsSavedAsync(string damaged)
    {
        XboxAccountManager account = SaveRunOut("o");
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = account.LoginAsync(interactive: false);
        Assert.Equal(["o.1.1"], _xbox.Sent);

        File.WriteAllText(damaged == "key" ? KeyPath : AccountPath, "cut off");
        _b.Enter();
        Assert.Null(Load().Account);
        _a.Enter();
        bool stillThere = File.Exists(AccountPath);
        answer.SetResult();
        await renewal;

        Assert.Equal("o.1.2", RestartedLogin(_a));
        Assert.True(stillThere, "the damaged file was deleted");
    }

    // The file is damaged before the sign-in reads it, or after.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnsavedSignInIsSavedOverADamagedFileAsync(bool damagedBefore)
    {
        if (OperatingSystem.IsWindows()) { return; }

        SaveRunOut("o");
        if (damagedBefore) { File.WriteAllText(AccountPath, "cut off"); }
        await _xbox.SignInUnsavedAsync(Load(), "n");
        if (!damagedBefore) { File.WriteAllText(AccountPath, "cut off"); }

        _b.Enter();
        Assert.Null(Load().Account);
        _a.Enter();

        Assert.True(XboxAccountManager.SaveUnsavedRenewal(), "the timer did not save the sign-in");
        Assert.Null(XboxAccountManager.LoginSaveFailure);
        Assert.Equal("n.2.2", RestartedLogin(_a));
    }

    // A damaged file that can be read again, because its key came back or the file itself.
    [Theory]
    [InlineData("key", false)]
    [InlineData("key", true)]
    [InlineData("file", false)]
    public async Task AFileThatCanBeReadAgainDoesNotKeepASignInFromBeingSavedAsync(string damaged, bool renewedMeanwhile)
    {
        if (OperatingSystem.IsWindows()) { return; }

        SaveRunOut("o");
        string path = damaged == "key" ? KeyPath : AccountPath;
        string whole = File.ReadAllText(path);
        File.WriteAllText(path, "cut off");
        XboxAccountManager account = Load();
        Assert.Null(account.Account);
        await _xbox.SignInUnsavedAsync(account, "n");
        string expected = "n.2.2";
        if (renewedMeanwhile)
        {
            RunOut(account);
            _xbox.Answering = SavedLoginOutlivesRefusedReadsTests.RefuseFolder;
            await account.LoginAsync(interactive: false);
            _xbox.Answering = null;
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            expected = "n.2.3";
        }
        File.WriteAllText(path, whole);

        // With its key back the file is the one the sign-in found. A file with other content came from somebody else.
        Assert.Equal(damaged == "key", XboxAccountManager.SaveUnsavedRenewal());
        Assert.Equal(expected, Load().Account?.RefreshToken);
        Assert.Equal(damaged == "key" ? expected : "o.1.1", RestartedLogin(_a));
    }

    // Microsoft answers the earlier session while the folder still refuses, or once it works again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateRenewalOfTheEarlierSessionLeavesAnUnsavedSignInAsync(bool folderWorksAgain)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager earlier = SaveRunOut("o");
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = earlier.LoginAsync(interactive: false);
        XboxAccountManager session = Load();
        _xbox.Answering = SavedLoginOutlivesRefusedReadsTests.RefuseFolder;
        await session.ImportAndLoginAsync(_xbox.Handover("n"), "");
        _xbox.Answering = null;
        string? code = XboxAccountManager.LoginSaveFailure;
        if (folderWorksAgain) { SavedLoginOutlivesRefusedReadsTests.OpenFolder(); }

        answer.SetResult();
        Exception? ended = await Record.ExceptionAsync(() => renewal);
        string? next = Load().Account?.RefreshToken;
        string? codeAfterwards = XboxAccountManager.LoginSaveFailure;
        if (!folderWorksAgain) { SavedLoginOutlivesRefusedReadsTests.OpenFolder(); }

        Assert.Equal("n.2.2", next);
        Assert.Equal("earlier-login-kept", code);
        Assert.Equal(code, codeAfterwards);
        Assert.IsType<XboxLoginException>(ended);
        Assert.True(XboxAccountManager.SaveUnsavedRenewal());
        Assert.Equal("n.2.2", RestartedLogin(_a));
    }

    [Fact]
    public async Task ALoginTakenOverWithADeadAccessTokenIsRenewedInTheSameCallAsync()
    {
        _b.Enter();
        XboxAccountManager other = SaveRunOut("o");
        _a.Enter();
        _xbox.Lifetime = TimeSpan.FromHours(-1);
        await Load().ImportAndLoginAsync(_xbox.Handover("n"), "");
        _xbox.Lifetime = TimeSpan.FromHours(8);

        _b.Enter();
        await other.LoginAsync(interactive: false);

        Assert.Equal(XboxAccounts.TitleHeader("n.2.3"), other.TitleHubAuthorizationHeader);
        Assert.Equal("n.2.3", RestartedLogin(_b));
        Assert.Equal(["n.2.1", "n.2.2"], _xbox.Sent);
    }

    [Theory]
    [InlineData("renewal")]
    [InlineData("refused access token")]
    [InlineData("display name")]
    public async Task ASignInOfTheOtherContainerIsTakenOverAsync(string started)
    {
        _b.Enter();
        XboxAccountManager other = SaveRunOut("o");
        Task renewal = Task.CompletedTask;
        TaskCompletionSource? answer = null;
        if (started == "renewal")
        {
            answer = _xbox.HoldNext();
            renewal = other.LoginAsync(interactive: false);
        }
        _a.Enter();
        await Load().ImportAndLoginAsync(_xbox.Handover("n"), "");

        _b.Enter();
        answer?.SetResult();
        await renewal;
        if (started == "refused access token") { Assert.False(other.ExpireTokens(), "the sign-in counts as lost"); }
        if (started == "display name") { await SaveTheDisplayNameAsync(other); }

        Assert.Equal("n.2.2", other.Account.RefreshToken);
        Assert.Equal("n", other.Xuid);
        Assert.Equal("name-of-n", other.DisplayName);
        Assert.Equal(other.Account.DeviceKeyPkcs8, other.Signer.ExportPkcs8Base64());
        Assert.Equal("n.2.2", RestartedLogin(_b));
    }

    // The other container saves its new login while this one has written its renewal and not replaced the file yet.
    [Fact]
    public async Task ASignInSavedWithoutTheLockIsNotReplacedByARenewalThatStoodStillAsync()
    {
        XboxAccountManager account = SaveRunOut("o");
        XboxAccountManager.BeforeReplace = () =>
        {
            XboxAccountManager.BeforeReplace = null;
            _xbox.SaveLogin("n", TimeSpan.FromHours(8));
        };

        await account.LoginAsync(interactive: false);

        Assert.Equal("n.2.1", account.Account.RefreshToken);
        Assert.Equal("n.2.1", RestartedLogin(_a));
    }

    [Fact]
    public async Task ALogOutOfTheOtherContainerIsNotUndoneByAHeldRenewalAsync()
    {
        XboxAccountManager account = SaveRunOut("o");
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = account.LoginAsync(interactive: false);

        _b.Enter();
        LogOut();
        _a.Enter();
        answer.SetResult();
        await renewal;

        Assert.False(File.Exists(AccountPath), "the renewal wrote the signed-out login back");
        Assert.False(XboxAccountManager.SaveUnsavedRenewal());
        Assert.False(File.Exists(AccountPath), "the timer wrote the signed-out login back");
        // The run that asked goes on with what it has.
        Assert.Equal("o.1.2", account.Account.RefreshToken);
    }

    // No login in a file can be spent then, so a renewal needs no room. Nothing can be saved, before the renewal is sent
    // or once Microsoft answers. Root may write into a read-only folder, so that case needs an ordinary user.
    [Theory]
    [InlineData("full disk")]
    [InlineData("read-only folder")]
    [InlineData("folder refused at the answer")]
    public async Task ALoginSignedOutInTheOtherContainerIsRenewedWithoutRoomAsync(string fault)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SaveRunOut("o");
        _b.Enter();
        LogOut();
        _a.Enter();
        UnixFileMode mode = File.GetUnixFileMode(AppConfig.ConfigDir);
        switch (fault)
        {
            case "full disk":
                File.CreateSymbolicLink(SavedLoginFileTests.ReservedPathOf(1), "/dev/full");
                break;
            case "read-only folder":
                File.SetUnixFileMode(AppConfig.ConfigDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                break;
            default:
                _xbox.Answering = () =>
                {
                    _xbox.Answering = null;
                    SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
                };
                break;
        }

        Exception? failure = await Record.ExceptionAsync(() => account.LoginAsync(interactive: false));
        OpenRefusedFolder();
        File.SetUnixFileMode(AppConfig.ConfigDir, mode);

        Assert.Null(failure);
        Assert.Equal(["o.1.1"], _xbox.Sent);
        Assert.Equal("o.1.2", account.Account.RefreshToken);
        Assert.False(account.TokensAreExpired());
        Assert.False(XboxAccountManager.SaveUnsavedRenewal());
        Assert.False(File.Exists(AccountPath), "the signed-out login is in the file again");
    }

    // The folder was empty once, and then a sign-in was saved there: its login is in a file that can be spent. So can the
    // login of a damaged file, which can be read again once its key is back.
    [Theory]
    [InlineData("new sign-in")]
    [InlineData("damaged")]
    public async Task ALoginWithAFileIsNotSentWithoutRoomAsync(string file)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SaveRunOut("o");
        if (file == "damaged")
        {
            File.WriteAllText(AccountPath, "cut off");
        }
        else
        {
            _b.Enter();
            LogOut();
            _a.Enter();
            await account.LoginAsync(interactive: false);
            await account.ImportAndLoginAsync(_xbox.Handover("n"), "");
            RunOut(account);
        }
        string? inMemory = account.Account.RefreshToken;
        int sent = _xbox.Sent.Count;
        File.CreateSymbolicLink(SavedLoginFileTests.ReservedPathOf(1), "/dev/full");

        await Assert.ThrowsAnyAsync<IOException>(() => account.LoginAsync(interactive: false));

        Assert.Equal(sent, _xbox.Sent.Count);
        Assert.Equal(inMemory, account.Account.RefreshToken);
    }

    // The login the other container renewed is in the file before this one asks.
    [Fact]
    public async Task ALoginRenewedByTheOtherContainerIsUsedWithoutAskingAgainAsync()
    {
        XboxAccountManager first = SaveRunOut("o");
        _b.Enter();
        XboxAccountManager second = Load();
        _a.Enter();
        await first.LoginAsync(interactive: false);

        _b.Enter();
        await second.LoginAsync(interactive: false);

        Assert.Equal(["o.1.1"], _xbox.Sent);
        Assert.Equal("o.1.2", second.Account.RefreshToken);
    }

    // The renewal of the other container is saved after this one was refused. Canceled: the look is cut short.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedRenewalLooksForTheLoginOfTheOtherContainerAsync(bool canceled)
    {
        XboxAccountManager first = SaveRunOut("o");
        _b.Enter();
        XboxAccountManager second = Load();
        _a.Enter();
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = first.LoginAsync(interactive: false);
        _b.Enter();
        using var cancellation = new CancellationTokenSource();
        Task refused = second.LoginAsync(interactive: false, cancellation.Token);
        // Both containers number their account managers from one, and still each has a reserved file of its own.
        Assert.Equal(2, Directory.GetFiles(AppConfig.ConfigDir, "*.reserved").Length);
        await Task.Delay(300);
        Assert.False(refused.IsCompleted, "did not look again");
        if (canceled)
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refused);
        }
        _a.Enter();
        answer.SetResult();
        await renewal;
        _b.Enter();
        await (canceled ? second.LoginAsync(interactive: false) : refused);

        Assert.Equal("o.1.2", first.Account.RefreshToken);
        Assert.Equal("o.1.2", second.Account.RefreshToken);
        Assert.Equal("o.1.2", RestartedLogin(_b));
    }

    // Passes with the released daemon too: a refused renewal that nobody else made still ends the sign-in.
    [Fact]
    public async Task ARefusedRenewalWithoutANewerLoginEndsTheSignInAsync()
    {
        XboxAccountManager account = SaveRunOut("o");
        _xbox.Spend("o.1.1");

        await Assert.ThrowsAsync<XboxLoginException>(
            () => account.LoginAsync(interactive: false).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal("o.1.1", RestartedLogin(_a));
    }

    [Fact]
    public async Task OnlyTheOldReservedFilesOfKilledContainersAreDeletedAsync()
    {
        string old = $"{AccountPath}.{Guid.NewGuid():N}.1.reserved";
        string young = $"{AccountPath}.{Guid.NewGuid():N}.1.reserved";
        File.WriteAllText(old, "");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-61));
        File.WriteAllText(young, "");
        File.SetLastWriteTimeUtc(young, DateTime.UtcNow.AddMinutes(-59));

        await SaveRunOut("o").LoginAsync(interactive: false);

        Assert.Equal([young], Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));
    }

    // Another process holds the lock file.
    [Fact]
    public async Task ARenewalWaitsInMemoryForTheLockFileAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SaveRunOut("o");
        using (HoldLockFile())
        {
            IOException held = await Assert.ThrowsAsync<IOException>(() => account.LoginAsync(interactive: false));
            // The one error of the open that a save waits for.
            Assert.Equal(11, held.HResult);
            Stopwatch tried = Stopwatch.StartNew();
            Assert.False(XboxAccountManager.SaveUnsavedRenewal());
            Assert.True(tried.ElapsedMilliseconds < 500, $"the timer waited {tried.ElapsedMilliseconds} ms");
            Assert.Equal("o.1.2", Load().Account?.RefreshToken);
            // A person's sign-in goes on without the lock.
            _b.Enter();
            await Load().ImportAndLoginAsync(_xbox.Handover("n"), "");
            Assert.Equal("n.2.2", SavedRefreshToken());
            _a.Enter();
        }

        Assert.False(XboxAccountManager.SaveUnsavedRenewal());
        Assert.Equal("n.2.2", RestartedLogin(_a));

        account = SaveRunOut("p");
        using (HoldLockFile())
        {
            await Assert.ThrowsAsync<IOException>(() => account.LoginAsync(interactive: false));
        }
        Assert.True(XboxAccountManager.SaveUnsavedRenewal());
        Assert.Equal("p.3.2", RestartedLogin(_a));
        Assert.True(File.Exists(LockPath));
    }

    [Fact]
    public async Task ALogOutFinishesAlthoughAnotherContainerHoldsTheLockFileAsync()
    {
        SaveRunOut("o");
        await using var commands = new SocketCommandInterface(0);
        using (HoldLockFile())
        {
            Stopwatch waited = Stopwatch.StartNew();
            CommandResponse loggedOut = await commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(loggedOut.Success, loggedOut.Error);
            // It asks for the lock first, because the holder can be about to put a renewed login in the file's place.
            Assert.True(waited.Elapsed >= XboxAccountManager.LoginFileLockWait, "the log out did not ask for the lock file");
            Assert.False(File.Exists(AccountPath));
        }
        Assert.True(File.Exists(LockPath));
    }

    [Fact]
    public async Task ARenewalWaitsForALockFileThatIsHeldForAMomentAsync()
    {
        XboxAccountManager account = SaveRunOut("o");
        FileStream held = HoldLockFile();
        Task released = Task.CompletedTask;
        _xbox.Answering = () => released = Task.Run(async () =>
        {
            await Task.Delay(500);
            await held.DisposeAsync();
        });

        await account.LoginAsync(interactive: false);
        await released;

        Assert.Equal("o.1.2", SavedRefreshToken());
    }

    [Fact]
    public async Task ASaveInAFolderThatRefusesTheLockFileDoesNotWaitAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager account = SaveRunOut("o");
        Stopwatch saving = new();
        _xbox.Answering = () =>
        {
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            saving.Start();
        };
        IOException refused = await Assert.ThrowsAnyAsync<IOException>(() => account.LoginAsync(interactive: false));
        saving.Stop();
        SavedLoginOutlivesRefusedReadsTests.OpenFolder();

        Assert.True(saving.Elapsed < TimeSpan.FromSeconds(1), $"the save took {saving.Elapsed}");
        Assert.Contains(LockPath, refused.Message, StringComparison.Ordinal);
        Assert.True(XboxAccountManager.SaveUnsavedRenewal());
        Assert.Equal("o.1.2", RestartedLogin(_a));
    }

    // The lock file was made by a container with another user. Root may open every file, so this needs an ordinary user.
    [Fact]
    public async Task ARenewalIsSavedAlthoughAnotherUserMadeTheLockFileAsync()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") { return; }

        XboxAccountManager account = SaveRunOut("o");
        File.WriteAllText(LockPath, "");
        File.SetUnixFileMode(LockPath, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Assert.Throws<UnauthorizedAccessException>(() => File.OpenWrite(LockPath));

        await account.LoginAsync(interactive: false);

        Assert.Equal("o.1.2", RestartedLogin(_a));

        // The handle that only reads still keeps everybody else out.
        using FileStream held = new(LockPath, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<IOException>(() => new FileStream(LockPath, FileMode.Open, FileAccess.Read, FileShare.None));
    }

    // The renewal of a sign-in that is only in memory is on its way. Its access token is still good for the next
    // session, which cannot save that Xbox Live refused it.
    [Fact]
    public async Task AFailedMarkOfANewerSessionLeavesTheNumberOfTheSignInAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        SaveRunOut("o");
        XboxAccountManager earlier = Load();
        await _xbox.SignInUnsavedAsync(earlier, "n");
        RunOut(earlier);
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = earlier.LoginAsync(interactive: false);
        Assert.Equal("n.2.2", _xbox.Sent[^1]);

        XboxAccountManager session = Load();
        Assert.False(session.TokensAreExpired());
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        Assert.NotNull(Record.Exception(() => { session.ExpireTokens(); }));
        SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        answer.SetResult();
        _ = await Record.ExceptionAsync(() => renewal);
        XboxAccountManager.SaveUnsavedRenewal();

        Assert.Equal("n.2.3", RestartedLogin(_a));
    }

    // The same for a login in the file. The change of the newer session is saved at once, or by the timer.
    [Theory]
    [InlineData("mark")]
    [InlineData("mark saved by the timer")]
    [InlineData("display name")]
    public async Task ASavedMarkOfANewerSessionLeavesTheLastSignInAsync(string change)
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager earlier = SaveRunOut("o");
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = earlier.LoginAsync(interactive: false);
        XboxAccountManager session = Load();
        switch (change)
        {
            case "mark":
                session.ExpireTokens();
                break;
            case "display name":
                await SaveTheDisplayNameAsync(session);
                break;
            default:
                SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
                Assert.NotNull(Record.Exception(() => { session.ExpireTokens(); }));
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
                Assert.True(XboxAccountManager.SaveUnsavedRenewal());
                break;
        }
        answer.SetResult();
        _ = await Record.ExceptionAsync(() => renewal);

        Assert.Equal("o.1.2", RestartedLogin(_a));
    }

    // After a log out, a renewed login of the other container still counts as saved, so no late sign-in erases it.
    [Fact]
    public async Task ARenewalAfterALogOutCountsAsSavedAsync()
    {
        SaveRunOut("o");
        LogOut();
        Assert.False(XboxAccountManager.SavedSinceLogOut);
        await SaveRunOut("n").LoginAsync(interactive: false);

        Assert.True(XboxAccountManager.SavedSinceLogOut);
    }

    // Container B could neither save its new login nor delete the earlier one, and A renews that earlier one.
    [Fact]
    public async Task AnUnsavedSignInLeavesTheLoginTheOtherContainerRenewedAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        XboxAccountManager other = SaveRunOut("o");
        _b.Enter();
        XboxAccountManager account = Load();
        await _xbox.SignInUnsavedAsync(account, "n");
        Assert.Equal("earlier-login-kept", XboxAccountManager.LoginSaveFailure);
        _a.Enter();
        await other.LoginAsync(interactive: false);

        _b.Enter();
        Assert.False(XboxAccountManager.SaveUnsavedRenewal());
        RunOut(account);
        await account.LoginAsync(interactive: false);

        Assert.Equal("n.2.3", account.Account.RefreshToken);
        Assert.Equal("n.2.3", Load().Account?.RefreshToken);
        Assert.Equal("earlier-login-kept", XboxAccountManager.LoginSaveFailure);
        Assert.Equal("o.1.2", SavedRefreshToken());
    }

    // The file as the released daemon writes it. Its form has not changed, so the released daemon reads ours too.
    [Fact]
    public async Task ALoginFileOfTheReleasedDaemonIsReadAndKeepsItsFormAsync()
    {
        string[] names =
        [
            "refresh_token",
            "refresh_token_issued_at",
            "displayName",
            "xuid",
            "device_key_pkcs8",
            "xboxlive_token",
            "xboxlive_uhs",
            "xboxlive_expires_at",
            "update_token",
            "update_uhs",
            "update_expires_at"
        ];
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        string released = $$"""
            {"refresh_token":"{{_xbox.Handover("o")}}","refresh_token_issued_at":"2026-01-02T03:04:05Z","displayName":"name-of-o",
            "xuid":"o","device_key_pkcs8":"{{signer.ExportPkcs8Base64()}}","xboxlive_token":"title","xboxlive_uhs":"o",
            "xboxlive_expires_at":"2026-01-02T03:04:05Z","update_token":"update","update_uhs":"o","update_expires_at":"2026-01-02T03:04:05Z"}
            """;
        File.WriteAllText(AccountPath, TokenStorageEncryption.Encrypt(released));

        XboxAccountManager account = Load();
        Assert.Equal("name-of-o", account.DisplayName);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), account.Account.RefreshTokenIssuedUtc);
        await account.LoginAsync(interactive: false);

        using JsonDocument saved = JsonDocument.Parse(TokenStorageEncryption.Decrypt(File.ReadAllText(AccountPath)));
        Assert.Equal("o.1.2", saved.RootElement.GetProperty("refresh_token").GetString());
        Assert.Equal(names, saved.RootElement.EnumerateObject().Select(field => field.Name));
    }

    /// <summary>The refresh token in the login file, or null without a file.</summary>
    internal static string? SavedRefreshToken() => SavedAccount()?.RefreshToken;

    /// <summary>The login in the login file, or null without a file.</summary>
    internal static XboxAccount? SavedAccount()
    {
        if (!File.Exists(AccountPath)) { return null; }
        string text = File.ReadAllText(AccountPath);
        string json = TokenStorageEncryption.IsEncrypted(text) ? TokenStorageEncryption.Decrypt(text) : text;
        return JsonSerializer.Deserialize(json, SerializationContext.Default.XboxAccount);
    }

    /// <summary>Lets the access tokens of an account manager run out, in its memory only.</summary>
    internal static void RunOut(XboxAccountManager account) => account.Account.XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1);

    /// <summary>A test that failed can leave the folder refused, which would fail every test after it.</summary>
    internal static void OpenRefusedFolder()
    {
        if (new DirectoryInfo(AppConfig.ConfigDir).LinkTarget != null) { SavedLoginOutlivesRefusedReadsTests.OpenFolder(); }
    }

    internal static XboxAccountManager LoadWith(HttpMessageHandler xbox)
    {
        XboxAccountManager account = SavedLoginOutlivesRefusedReadsTests.Load();
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox, disposeHandler: false));
        return account;
    }

    // A login without a name whose access tokens are still good asks for the name only.
    private static async Task SaveTheDisplayNameAsync(XboxAccountManager account)
    {
        account.Account.DisplayName = null;
        account.Account.XboxLiveExpiresAt = DateTime.UtcNow.AddHours(8);
        account.Account.UpdateExpiresAt = DateTime.UtcNow.AddHours(8);
        await account.LoginAsync(interactive: false);
    }

    internal static void LogOut()
    {
        lock (XboxAccountManager.StoreLock)
        {
            File.Delete(AccountPath);
            XboxAccountManager.ForgetSignIns();
        }
    }

    internal static FileStream HoldLockFile() => new(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    // A login in the file, with access tokens that have run out.
    private XboxAccountManager SaveRunOut(string account)
    {
        _xbox.SaveLogin(account, TimeSpan.FromHours(-1));
        return Load();
    }

    private XboxAccountManager Load() => LoadWith(_xbox);

    private string? RestartedLogin(Container container)
    {
        container.Restart();
        return Load().Account?.RefreshToken;
    }

    /// <summary>What the account managers of one container share in memory. Entering one puts its values in place.</summary>
    internal sealed class Container
    {
        private static readonly FieldInfo[] Fields = new[] { "_unsavedRenewal", "_lastSignIn", "_lastSaved", "_lastLogOut", "_reservedPrefix" }
            .Select(name => typeof(XboxAccountManager).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!).ToArray();

        private static Container? _current;
        private object?[] _values = NewProcess();

        private static object?[] NewProcess() => [null, 0L, 0L, 0L, $"{AccountPath}.{Guid.NewGuid():N}."];

        /// <summary>The container the values in place belong to. A test enters it again when it ends.</summary>
        public static Container Capture() => _current = new Container();

        public void Enter()
        {
            if (_current == this) { return; }
            _current!._values = Fields.Select(field => field.GetValue(null)).ToArray();
            _current = this;
            Put();
        }

        public void Restart()
        {
            Enter();
            _values = NewProcess();
            Put();
        }

        private void Put()
        {
            for (int i = 0; i < Fields.Length; i++) { Fields[i].SetValue(null, _values[i]); }
        }
    }

    /// <summary>
    /// A Microsoft that accepts each refresh token once and records each one it was asked with, and an Xbox Live with one
    /// game. It refuses the access token it is told to, and the user id of an account the token does not belong to.
    /// </summary>
    internal sealed class XboxAccounts() : DelegatingHandler(new CatalogHandler(["OWNED"], 1024))
    {
        private readonly HashSet<string> _live = [];
        private int _signIns;
        private TaskCompletionSource? _hold;

        public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(8);
        public Action? Answering { get; set; }
        public List<string> Sent { get; } = [];

        // The account of the person who enters a sign-in code. Null while nobody has.
        public string? CodeAccount { get; set; }
        public bool CodeEntered { get; private set; }

        // Xbox Live refuses this account itself, as after a ban, while Microsoft still renews its login.
        public string? RefusedAccount { get; set; }

        // A read with this access token is refused with this status, once RefuseNow is set.
        public string? RefusedAccess { get; set; }
        public HttpStatusCode RefusedStatus { get; set; } = HttpStatusCode.Unauthorized;
        public TaskCompletionSource RefusedRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RefuseNow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentQueue<(string Path, string Authorization)> Reads { get; } = new();

        public static string TitleAccess(string token) => "title-of-" + token;
        public static string UpdateAccess(string token) => "update-of-" + token;
        public static string TitleHeader(string token) => $"XBL3.0 x={token.Split('.')[0]};{TitleAccess(token)}";

        // A refusal with the error body Microsoft documents for Xbox Live.
        public static HttpResponseMessage Refusal(HttpStatusCode status)
            => Json("""{"errorCode":8377,"errorMessage":"XUID specified in the claim does not match URI XUID."}""", status);

        // A new sign-in at Microsoft, as the refresh token the manager hands over.
        public string Handover(string account)
        {
            string token = $"{account}.{++_signIns}.1";
            _live.Add(token);
            return token;
        }

        // Puts a login of the account into the file, in its plain form.
        public void SaveLogin(string account, TimeSpan lifetime)
        {
            string token = Handover(account);
            using XblRequestSigner signer = XblRequestSigner.CreateNew();
            File.WriteAllText(AccountPath, JsonSerializer.Serialize(new XboxAccount
            {
                RefreshToken = token,
                RefreshTokenIssuedUtc = DateTime.UtcNow,
                DisplayName = "name-of-" + account,
                Xuid = account,
                DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
                XboxLiveToken = TitleAccess(token),
                XboxLiveUhs = account,
                XboxLiveExpiresAt = DateTime.UtcNow + lifetime,
                UpdateToken = UpdateAccess(token),
                UpdateUhs = account,
                UpdateExpiresAt = DateTime.UtcNow + lifetime
            }, SerializationContext.Default.XboxAccount));
        }

        // An account manager with a login from the file whose access tokens are still good.
        public XboxAccountManager SignedInAccount()
        {
            SaveLogin("o", TimeSpan.FromHours(8));
            return LoadWith(this);
        }

        // The folder is refused once Microsoft has answered the renewal, so the renewed login stays in memory.
        public async Task RenewUnsavedAsync(XboxAccountManager session)
        {
            Answering = SavedLoginOutlivesRefusedReadsTests.RefuseFolder;
            await Assert.ThrowsAnyAsync<IOException>(() => session.LoginAsync(interactive: false));
            Answering = null;
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        // The folder is refused once Microsoft has accepted the sign-in, so its login stays in memory.
        public async Task SignInUnsavedAsync(XboxAccountManager session, string account)
        {
            bool refused = false;
            Answering = () =>
            {
                SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
                refused = true;
            };
            try
            {
                await session.ImportAndLoginAsync(Handover(account), "");
            }
            finally
            {
                Answering = null;
                if (refused) { SavedLoginOutlivesRefusedReadsTests.OpenFolder(); }
            }
            Assert.NotNull(XboxAccountManager.LoginSaveFailure);
        }

        // Inline continuations: the test goes on only after the renewal has ended.
        public TaskCompletionSource HoldNext() => _hold = new();
        public void Spend(string token) => _live.Remove(token);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(CancellationToken.None);
            switch (uri.Host)
            {
                case "login.live.com" when uri.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal):
                    return Json("""{"device_code":"test-device","user_code":"TESTCODE","verification_uri":"https://www.microsoft.com/link","interval":1,"expires_in":900}""");
                case "login.live.com":
                    return await AnswerTokenRequestAsync(body, cancellationToken);
                case "device.auth.xboxlive.com":
                    return Json("""{"Token":"device"}""");
                case "user.auth.xboxlive.com" when RefusedAccount != null && TokenIn(body).StartsWith(RefusedAccount + ".", StringComparison.Ordinal):
                    return Json("""{"XErr":2148916227}""", HttpStatusCode.Unauthorized);
                case "user.auth.xboxlive.com":
                    return Json($$"""{"Token":"user-of-{{TokenIn(body)}}"}""");
                case "xsts.auth.xboxlive.com":
                    string token = TokenIn(body);
                    string access = body.Contains(AppConfig.UpdateRelyingParty, StringComparison.Ordinal) ? UpdateAccess(token) : TitleAccess(token);
                    string account = token.Split('.')[0];
                    return Json($$"""{"Token":"{{access}}","NotAfter":"{{DateTime.UtcNow + Lifetime:O}}","DisplayClaims":{"xui":[{"uhs":"{{account}}","xid":"{{account}}"}]} }""");
                default:
                    return await ReadAsync(request, cancellationToken);
            }
        }

        private async Task<HttpResponseMessage> AnswerTokenRequestAsync(string body, CancellationToken cancellationToken)
        {
            string sent = QueryHelpers.ParseQuery(body).GetValueOrDefault("refresh_token").ToString();
            string next;
            if (sent.Length == 0)
            {
                if (CodeAccount == null) { return Json("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest); }
                next = Handover(CodeAccount);
                CodeEntered = true;
            }
            else
            {
                Sent.Add(sent);
                // A refusal is never held.
                if (!_live.Remove(sent)) { return Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest); }
                TaskCompletionSource? hold = _hold;
                _hold = null;
                string[] parts = sent.Split('.');
                next = $"{parts[0]}.{parts[1]}.{int.Parse(parts[2], CultureInfo.InvariantCulture) + 1}";
                _live.Add(next);
                if (hold != null) { await hold.Task.WaitAsync(cancellationToken); }
            }
            Answering?.Invoke();
            return Json($$"""{"access_token":"access-of-{{next}}","refresh_token":"{{next}}"}""");
        }

        // The profile, the library and the packages. The catalog is anonymous.
        private async Task<HttpResponseMessage> ReadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            string? authorization = request.Headers.Authorization?.ToString();
            if (authorization == null) { return await base.SendAsync(request, cancellationToken); }

            Reads.Enqueue((path, authorization));
            if (RefusedAccess != null && authorization.EndsWith(";" + RefusedAccess, StringComparison.Ordinal))
            {
                RefusedRead.TrySetResult();
                await RefuseNow.Task.WaitAsync(cancellationToken);
                return Refusal(RefusedStatus);
            }
            string account = TokenIn(authorization).Split('.')[0];
            if (path.Contains("xuid(", StringComparison.Ordinal) && !path.Contains($"xuid({account})", StringComparison.Ordinal))
            {
                return Refusal(HttpStatusCode.Forbidden);
            }
            return request.RequestUri.Host == "profile.xboxlive.com"
                ? Json($$"""{"profileUsers":[{"settings":[{"id":"Gamertag","value":"name-of-{{account}}"}]}]}""")
                : await base.SendAsync(request, cancellationToken);
        }

        private static string TokenIn(string text) => Regex.Match(text, @"-of-([a-z]+\.\d+\.\d+)").Groups[1].Value;

        private static HttpResponseMessage Json(string text, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(text) };
    }
}

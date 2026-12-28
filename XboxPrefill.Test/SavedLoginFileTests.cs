using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using LancachePrefill.Common;
using Microsoft.AspNetCore.WebUtilities;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Models.Exceptions;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// The file with the saved login when its disk refuses a delete or a save, or left it full of zero bytes, and the login
/// Microsoft renewed meanwhile. Every test starts with an empty Config folder.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class SavedLoginFileTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose()
    {
        lock (XboxAccountManager.StoreLock)
        {
            XboxAccountManager.ForgetSignIns();
        }
        _emptyConfig.Dispose();
    }

    // The folder in the file's place makes the delete itself fail on every system.
    [Fact]
    public async Task ADeleteThatIsRefusedKeepsTheSessionAndTheKeyAsync()
    {
        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        Directory.CreateDirectory(AccountPath);
        File.WriteAllText(keyPath, "saved-key");
        await using var commands = new SocketCommandInterface(0);
        SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", true);

        CommandResponse refused = await commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);

        Assert.False(refused.Success, $"Log out answered '{refused.Message}' although the delete was refused");
        Assert.True(File.Exists(keyPath), "the key of a login that stays was deleted");
        CommandResponse status = await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn, "a log out that failed signed the container out");
    }

    [Fact]
    public void AFileFullOfZeroBytesHoldsNoLogin()
    {
        File.WriteAllBytes(AccountPath, new byte[64]);

        Assert.False(SavedLoginOutlivesRefusedReadsTests.Load().HasRefreshToken);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ALogOutClearsTheSignInFailureInStatusAsync(string command)
    {
        if (OperatingSystem.IsWindows()) { return; }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        await using var commands = new SocketCommandInterface(0);
        CommandRequest signIn = command == "login"
            ? new CommandRequest { Id = "sign-in", Type = command }
            : DaemonCommandTests.EncryptedAutoLogin();

        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            CommandResponse started = await commands.HandleCommandAsync(signIn, CancellationToken.None);
            Assert.True(started.Success, started.Error);
            DateTime limit = DateTime.UtcNow.AddSeconds(10);
            StatusData failed;
            while ((failed = Assert.IsType<StatusData>(
                (await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None)).Data)).IsLoggingIn)
            {
                Assert.True(DateTime.UtcNow < limit, "the sign-in did not end");
                await Task.Delay(10);
            }
            Assert.Equal("login-file-unreadable", failed.SignInFailure);
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        CommandResponse loggedOut = await commands.HandleCommandAsync(
            new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);
        Assert.True(loggedOut.Success, loggedOut.Error);

        StatusData after = Assert.IsType<StatusData>(
            (await commands.HandleCommandAsync(new CommandRequest { Id = "status-after", Type = "status" }, CancellationToken.None)).Data);
        Assert.Null(after.SignInFailure);
    }

    // The access runs out after the library was read, and the folder is refused only until the second game is asked for.
    [Fact]
    public async Task ARenewalThatCannotBeSavedFailsOnlyOneGameOfARunAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("game-renewed", "game-renewed-twice");
        bool refused = false;
        void OpenOnce()
        {
            if (refused) { SavedLoginOutlivesRefusedReadsTests.OpenFolder(); }
            refused = false;
        }
        using var duringAnswer = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, request =>
        {
            if (request.RequestUri!.Host == "login.live.com" && !refused)
            {
                SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
                refused = true;
            }
            return null;
        });
        XboxAccountManager account = LoadRunOut("game-saved");
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(duringAnswer));
        account.Account.XboxLiveExpiresAt = DateTime.UtcNow.AddHours(1);
        using var games = new XboxWithGames(libraryRead: () =>
        {
            account.Account.XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1);
        }, secondGameAskedFor: OpenOnce);
        using var clients = new HttpClientFactory(AnsiConsole.Console, account, games, games);
        XboxManager session = TopFallbackCountTests.CreateSession(clients, Path.Combine(AppConfig.ConfigDir, "finished.json"));
        var protocol = new PrefillProtocol(2, "2");
        await using var commands = new SocketCommandInterface(0, protocol, (run, cancellationToken) => run.OperationId == "games"
            ? session.DownloadMultipleAppsAsync(run, cancellationToken)
            : Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        CommandRequest start = ConcurrentPrefillTests.Start("games", protocol);
        start.Parameters!["appIds"] = "[\"G1\",\"G2\",\"G3\"]";
        // Xbox names the version of a game only with its package, so these games still need the login.
        start.Parameters["cachedApps"] = "[{\"appId\":\"G2\",\"revision\":\"revision-1\"},{\"appId\":\"G3\",\"revision\":\"revision-1\"}]";
        OwnedOperationCoordinator owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
            .GetField("_prefillOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(commands)!;
        TextWriter originalOutput = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(TextWriter.Synchronized(output));
        try
        {
            CommandResponse works = await commands.HandleCommandAsync(ConcurrentPrefillTests.Start("works", protocol), CancellationToken.None);
            Assert.True(works.Success, works.Error);
            CommandResponse started = await commands.HandleCommandAsync(start, CancellationToken.None);
            Assert.True(started.Success, started.Error);
            await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().All(run => run.OperationId != "games"));
        }
        finally
        {
            Console.SetOut(originalOutput);
            OpenOnce();
        }

        OperationPage ended = owner.GetOperation("games", 0, 100)!;
        Assert.Equal(["failed", "already_cached", "already_cached"], ended.Items.Select(item => item.Result));
        Assert.Contains(output.ToString().Split('\n'), line =>
            line.Contains("Download error for Game G1", StringComparison.Ordinal)
            && line.Contains(AppConfig.ConfigDir, StringComparison.Ordinal));
        Assert.Equal(["content-G2 XBL3.0 x=test-uhs;test-token", "content-G3 XBL3.0 x=test-uhs;test-token"], games.PackagesAskedFor);
        Assert.Equal(["game-saved"], xbox.SentTokens);
        // The run says that a game failed, and not that the login is lost.
        Assert.Equal("failed", ended.Operation.State);
        Assert.Equal("download-failed", ended.Operation.Reason);
        Assert.Contains(owner.GetActiveOperations(), run => run.OperationId == "works");
        CommandResponse status = await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn, "the container is signed out");
        Assert.Equal("game-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task ARenewalALogInCouldNotSaveSignsTheNextLogInInAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("login-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("login-saved"), xbox);

        // Checked before the log in, which would otherwise send the used token to Microsoft itself.
        Assert.Equal("login-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
        await using var commands = new SocketCommandInterface(0);
        CommandResponse started = await commands.HandleCommandAsync(new CommandRequest { Id = "login", Type = "login" }, CancellationToken.None);
        Assert.True(started.Success, started.Error);
        // A log in that asks for a code waits until the code is entered, and does not end.
        await ((Task)typeof(SocketCommandInterface).GetField("_loginTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(commands)!).WaitAsync(TimeSpan.FromSeconds(10));
        CommandResponse status = await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn, "the next log in did not sign in");
        Assert.Equal(["login-saved"], xbox.SentTokens);
    }

    [Fact]
    public async Task ALogOutForgetsARenewalThatCouldNotBeSavedAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("logout-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("logout-saved"), xbox);
        await using var commands = new SocketCommandInterface(0);

        CommandResponse loggedOut = await commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);

        Assert.True(loggedOut.Success, loggedOut.Error);
        Assert.False(SavedLoginOutlivesRefusedReadsTests.Load().HasRefreshToken);
    }

    [Fact]
    public async Task TwoRenewalsThatCouldNotBeSavedLeaveTheNewestLoginAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("twice-renewed", "twice-renewed-again");
        await FailToSaveTheRenewalAsync(LoadRunOut("twice-saved"), xbox);
        await FailToSaveTheRenewalAsync(SavedLoginOutlivesRefusedReadsTests.Load(), xbox);

        Assert.Equal("twice-renewed-again", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
        Assert.Equal(["twice-saved", "twice-renewed"], xbox.SentTokens);
    }

    // Xbox refuses the account of the second renewal, so that login is saved before the question for a code.
    [Fact]
    public async Task ARefusedAccountWhoseRenewalsCouldNotBeSavedKeepsTheNewestLoginAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("banned-renewed", "banned-renewed-again");
        await FailToSaveTheRenewalAsync(LoadRunOut("banned-saved"), xbox);
        xbox.RefusesTheAccount = true;
        await FailToSaveTheRenewalAsync(SavedLoginOutlivesRefusedReadsTests.Load(), xbox);

        Assert.Equal("banned-renewed-again", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task RefusedTokensOfAnUnsavedRenewalAreNotUsedAgainAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("refused-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("refused-saved"), xbox);
        XboxAccountManager session = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.False(session.TokensAreExpired());

        Exception? failure;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            failure = Record.Exception(session.ExpireTokens);
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        Assert.IsAssignableFrom<IOException>(failure);
        XboxAccountManager next = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("refused-renewed", next.Account?.RefreshToken);
        Assert.True(next.TokensAreExpired());
    }

    [Fact]
    public async Task ALoginSavedAfterAnUnsavedRenewalCountsAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("replaced-renewed", "replacing-login");
        await FailToSaveTheRenewalAsync(LoadRunOut("replaced-saved"), xbox);
        XboxAccountManager other = SavedLoginOutlivesRefusedReadsTests.Load();
        SelectedAppsEstimateTests.SetField(other, "_client", new HttpClient(xbox));
        await other.ImportAndLoginAsync("handed-over", "");

        Assert.Equal("replacing-login", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task ALateUnsavedRenewalDoesNotReplaceTheLoginOfAnotherAccountAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("other-account", "late-renewed", "other-account-renewed");
        XboxAccountManager first = LoadRunOut("late-saved");
        XboxAccountManager second = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("late-saved", second.Account?.RefreshToken);
        XboxAccountManager third = SavedLoginOutlivesRefusedReadsTests.Load();
        SelectedAppsEstimateTests.SetField(third, "_client", new HttpClient(xbox));
        await third.ImportAndLoginAsync("handed-over-late", "");

        SelectedAppsEstimateTests.SetField(first, "_client", new HttpClient(xbox));
        await Assert.ThrowsAsync<XboxLoginException>(() => first.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        XboxAccountManager other = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("other-account", other.Account?.RefreshToken);

        await FailToSaveTheRenewalAsync(other, xbox);
        Assert.Equal("other-account-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
        Assert.Equal(["handed-over-late", "late-saved", "other-account"], xbox.SentTokens);
    }

    // Every save of an account manager that was made before the log out. A whole log out waits for these saves, so they
    // run after it here.
    [Theory]
    [InlineData("renewal")]
    [InlineData("renewal of a refused account")]
    [InlineData("canceled renewal")]
    [InlineData("login of the app")]
    [InlineData("player name")]
    public async Task NoLateSaveBringsALoginBackAfterALogOutAsync(string save)
    {
        using var xbox = new RenewingXbox("late-renewed", "late-code") { RefusesTheAccount = save == "renewal of a refused account" };
        using var held = new AccountRefreshTests.LoginHandler();
        using var cancellation = new CancellationTokenSource();
        XboxAccountManager account = LoadRunOut("late-saved");
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(save == "canceled renewal" ? held : xbox));
        if (save == "player name")
        {
            account.Account.XboxLiveExpiresAt = DateTime.UtcNow.AddHours(1);
            account.Account.DisplayName = null;
        }
        await using var commands = new SocketCommandInterface(0);
        CommandResponse loggedOut = await commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);
        Assert.True(loggedOut.Success, loggedOut.Error);

        Task late = save == "login of the app" ? account.ImportAndLoginAsync("handed-over", "") : account.LoginAsync(cancellationToken: cancellation.Token);
        if (save == "canceled renewal")
        {
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            held.Release.TrySetResult();
        }
        Exception? refusal = await Record.ExceptionAsync(() => late.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.False(File.Exists(AccountPath), $"the {save} saved its login after the log out");
        Assert.IsType<XboxLoginException>(refusal);
    }

    [Fact]
    public async Task UnsavedRenewalIsWrittenWhenClockAdvancesOneMinuteAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("clock-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("clock-saved"), xbox);

        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        await using var commands = new SocketCommandInterface(0, clock);
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        object progress = SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_progress");
        progress.GetType().GetField("_logSink", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(progress, new DaemonLogSink(line => logs.Enqueue(line)));
        await commands.StartAsync();

        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            clock.Advance(TimeSpan.FromSeconds(60));
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }
        Assert.DoesNotContain(logs, line => line.Contains("[WARN]", StringComparison.Ordinal) || line.Contains("[ERROR]", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(60));

        Assert.Contains(logs, line => line.Contains("Saved previously unsaved Xbox login renewal", StringComparison.Ordinal));
        lock (XboxAccountManager.StoreLock)
        {
            XboxAccountManager.ForgetSignIns();
        }
        Assert.Equal("clock-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task UnsavedRenewalIsWrittenAtStopAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("stop-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("stop-saved"), xbox);

        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        await using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();

        await commands.StopAsync();

        lock (XboxAccountManager.StoreLock)
        {
            XboxAccountManager.ForgetSignIns();
        }
        Assert.Equal("stop-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task UnsavedRenewalIsNotWrittenAfterLogOutAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("out-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("out-saved"), xbox);

        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        await using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();

        CommandResponse loggedOut = await commands.HandleCommandAsync(
            new CommandRequest { Id = "logout", Type = "logout" },
            CancellationToken.None);
        Assert.True(loggedOut.Success, loggedOut.Error);

        clock.Advance(TimeSpan.FromSeconds(60));
        await commands.StopAsync();

        Assert.False(File.Exists(AccountPath));
        Assert.False(SavedLoginOutlivesRefusedReadsTests.Load().HasRefreshToken);
    }

    [Fact]
    public async Task UnsavedRenewalDoesNotReplaceANewerLoginAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("old-renewed", "newer-login");
        await FailToSaveTheRenewalAsync(LoadRunOut("old-saved"), xbox);
        XboxAccountManager other = SavedLoginOutlivesRefusedReadsTests.Load();
        SelectedAppsEstimateTests.SetField(other, "_client", new HttpClient(xbox));
        await other.ImportAndLoginAsync("handed-over", "");

        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        await using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        clock.Advance(TimeSpan.FromSeconds(60));
        await commands.StopAsync();

        lock (XboxAccountManager.StoreLock)
        {
            XboxAccountManager.ForgetSignIns();
        }
        Assert.Equal("newer-login", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task RenewalReceivingHtmlPageWithStatus200FailsAndKeepsSavedLoginAsync()
    {
        using var xbox = new HtmlTokenPageHandler();
        XboxAccountManager account = LoadRunOut("kept-after-html");
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox));

        await Assert.ThrowsAsync<JsonException>(() => account.LoginAsync(interactive: false).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal("kept-after-html", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    private sealed class HtmlTokenPageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>Microsoft sign-in</body></html>", System.Text.Encoding.UTF8, "text/html")
            });
    }

    [Fact]
    public async Task ARenewalIsNotSentWhileTheFolderIsRefusedAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("new-token");
        XboxAccountManager account = LoadRunOut("old-token");
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox));

        Exception? failure;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            failure = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            lock (XboxAccountManager.StoreLock)
            {
                XboxAccountManager.ForgetSignIns();
            }
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        IOException ioError = Assert.IsAssignableFrom<IOException>(failure);
        Assert.Contains(AppConfig.ConfigDir, ioError.Message, StringComparison.Ordinal);
        Assert.Empty(xbox.SentTokens);

        XboxAccountManager restarted = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("old-token", restarted.Account?.RefreshToken);
        SelectedAppsEstimateTests.SetField(restarted, "_client", new HttpClient(xbox));
        await restarted.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["old-token"], xbox.SentTokens);
        Assert.Equal("new-token", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task ARenewalIsNotSentOnAFullDiskAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("new-token");
        XboxAccountManager account = LoadRunOut("old-token");
        byte[] originalBytes = File.ReadAllBytes(AccountPath);
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox));
        string reservedPath = ReservedPathOf(account);
        File.CreateSymbolicLink(reservedPath, "/dev/full");

        Exception? failure;
        bool linkGone;
        try
        {
            failure = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            linkGone = new FileInfo(reservedPath).LinkTarget is null;
            if (!linkGone) { File.Delete(reservedPath); }
        }

        IOException ioError = Assert.IsAssignableFrom<IOException>(failure);
        Assert.Contains("no space left on device", ioError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(xbox.SentTokens);
        Assert.True(linkGone, "the symbolic link to /dev/full was left behind");
        Assert.False(File.Exists(reservedPath));
        Assert.Equal(originalBytes, File.ReadAllBytes(AccountPath));
        Assert.Equal("old-token", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImportedLoginIsNotSentWhenSpaceCannotBeReservedAsync(bool fullDisk)
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("imported-renewed");
        XboxAccountManager account = LoadRunOut("import-saved");
        byte[] originalBytes = File.ReadAllBytes(AccountPath);
        string? originalRefresh = account.Account?.RefreshToken;
        DateTime? originalIssued = account.Account?.RefreshTokenIssuedUtc;
        string? originalDeviceKey = account.Account?.DeviceKeyPkcs8;
        XblRequestSigner? originalSigner = account.Signer;
        using XblRequestSigner replacementSigner = XblRequestSigner.CreateNew();
        string replacementKey = replacementSigner.ExportPkcs8Base64();
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox));
        string reservedPath = ReservedPathOf(account);

        Exception? failure;
        bool linkGone = true;
        if (fullDisk)
        {
            File.CreateSymbolicLink(reservedPath, "/dev/full");
        }
        else
        {
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        }
        try
        {
            failure = await Record.ExceptionAsync(() => account.ImportAndLoginAsync("imported-token", replacementKey).WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (fullDisk)
            {
                linkGone = new FileInfo(reservedPath).LinkTarget is null;
                if (!linkGone) { File.Delete(reservedPath); }
            }
            else
            {
                lock (XboxAccountManager.StoreLock)
                {
                    XboxAccountManager.ForgetSignIns();
                }
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            }
        }

        IOException ioError = Assert.IsAssignableFrom<IOException>(failure);
        if (fullDisk)
        {
            Assert.Contains("no space left on device", ioError.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(linkGone, "the symbolic link to /dev/full was left behind");
            Assert.False(File.Exists(reservedPath));
        }
        else
        {
            Assert.Contains(AppConfig.ConfigDir, ioError.Message, StringComparison.Ordinal);
        }
        Assert.Empty(xbox.SentTokens);
        Assert.Equal(originalRefresh, account.Account?.RefreshToken);
        Assert.Equal(originalIssued, account.Account?.RefreshTokenIssuedUtc);
        Assert.Equal(originalDeviceKey, account.Account?.DeviceKeyPkcs8);
        Assert.Same(originalSigner, account.Signer);
        Assert.Equal(originalBytes, File.ReadAllBytes(AccountPath));

        XboxAccountManager restarted = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("import-saved", restarted.Account?.RefreshToken);
        SelectedAppsEstimateTests.SetField(restarted, "_client", new HttpClient(xbox));
        await restarted.ImportAndLoginAsync("imported-token", replacementKey).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["imported-token"], xbox.SentTokens);
        Assert.Equal("imported-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Theory]
    [InlineData("renewal")]
    [InlineData("refused-account")]
    [InlineData("import-without-key")]
    public async Task ARenewalReservesItsFileAndKeyBeforeSendingAsync(string scenario)
    {
        if (OperatingSystem.IsWindows()) { return; }

        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        using var xbox = new RenewingXbox("reserved-renewed", "unused") { RefusesTheAccount = scenario == "refused-account" };
        XboxAccountManager account = scenario == "import-without-key"
            ? SavedLoginOutlivesRefusedReadsTests.Load()
            : LoadRunOut("reserved-saved");
        if (scenario == "import-without-key")
        {
            Assert.False(File.Exists(keyPath));
        }

        bool observed = false;
        int reservedCount = 0;
        long reservedLength = 0;
        UnixFileMode reservedMode = 0;
        string reservedInode = "";
        bool keyValid = false;
        using var observer = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, request =>
        {
            if (request.RequestUri!.Host == "login.live.com" && !observed)
            {
                observed = true;
                string[] reservedFiles = Directory.GetFiles(AppConfig.ConfigDir, "*.reserved");
                reservedCount = reservedFiles.Length;
                if (reservedFiles.Length == 1)
                {
                    string reservedFile = reservedFiles[0];
                    reservedLength = new FileInfo(reservedFile).Length;
                    if (!OperatingSystem.IsWindows())
                    {
                        reservedMode = File.GetUnixFileMode(reservedFile);
                    }
                    reservedInode = ReadInode(reservedFile);
                }
                keyValid = File.Exists(keyPath) && Convert.FromBase64String(File.ReadAllText(keyPath)).Length == 32;
            }
            return null;
        });
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(observer));

        if (scenario == "refused-account")
        {
            await Assert.ThrowsAsync<XboxLoginException>(() => account.LoginAsync(interactive: true).WaitAsync(TimeSpan.FromSeconds(10)));
        }
        else if (scenario == "import-without-key")
        {
            await account.ImportAndLoginAsync("imported-refresh", "").WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            await account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.True(observed, "Microsoft was never contacted");
        Assert.Equal(1, reservedCount);
        Assert.True(reservedLength >= 64 * 1024, $"reserved file held {reservedLength} bytes");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, reservedMode);
        Assert.True(keyValid, "storage.key was missing or did not decode to 32 bytes while Microsoft answered");
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));
        Assert.Equal(reservedInode, ReadInode(AccountPath));
        Assert.Equal("reserved-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task ACommandNeedingXboxWithRefusedFolderKeepsTheDaemonSignedInAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new RenewingXbox("should-not-be-sent");
        XboxAccountManager account = LoadRunOut("signed-in-saved");
        var presented = new LoginCancelTests.PresentRecorder();
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox));
        SelectedAppsEstimateTests.SetField(account, "_authProvider", presented);
        using var clients = new HttpClientFactory(AnsiConsole.Console, account,
            new CatalogHandler(["OWNED"], 1024), new CatalogHandler(["OWNED"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["OWNED"]);
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
        SelectedAppsEstimateTests.SetField(commands, "_api", api);
        SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", true);

        CommandResponse read;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            read = await commands.HandleCommandAsync(
                new CommandRequest { Id = "read", Type = "get-owned-games" },
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        Assert.False(read.Success);
        Assert.False(read.RequiresLogin);
        Assert.NotNull(read.Error);
        Assert.Contains(AppConfig.ConfigDir, read.Error, StringComparison.Ordinal);
        StatusData status = Assert.IsType<StatusData>(
            (await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None)).Data);
        Assert.True(status.IsLoggedIn);
        Assert.False(presented.Presented.Task.IsCompleted);
        Assert.Empty(xbox.SentTokens);
    }

    [Fact]
    public async Task ALoginCommandOnAFullDiskFailsWithoutSendingOrAskingForACodeAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        using var xbox = new RenewingXbox("should-not-be-sent");
        LoadRunOut("daemon-login-saved");
        long lastSignIn = (long)typeof(XboxAccountManager)
            .GetField("_lastSignIn", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null)!;
        string reservedPath = $"{AccountPath}.{lastSignIn + 1}.reserved";
        File.CreateSymbolicLink(reservedPath, "/dev/full");
        int port = CacheStatusTests.GetUnusedTcpPort();
        await using var commands = new SocketCommandInterface(port);
        CacheStatusTests.LoginFailurePush.HeldLine renewal =
            CancelLoginKeepsAccountStoreTests.HoldLoginStart(commands, "Refreshing Xbox access token");
        bool askedForCode = false;
        bool linkGone = false;
        JsonElement ending;
        try
        {
            await commands.StartAsync();
            object server = SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_socketServer");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(
                () => ((System.Collections.IDictionary)SavedLoginOutlivesRefusedReadsTests.PrivateField(server, "_clients")).Count == 1);

            CommandResponse started = await commands.HandleCommandAsync(
                new CommandRequest { Id = "sign-in", Type = "login" },
                CancellationToken.None);
            Assert.True(started.Success, started.Error);
            await renewal.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            object api = SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_api");
            object manager = SavedLoginOutlivesRefusedReadsTests.PrivateField(api, "_xboxManager");
            var account = (XboxAccountManager)SavedLoginOutlivesRefusedReadsTests.PrivateField(manager, "_accountManager");
            Assert.Equal(reservedPath, ReservedPathOf(account));
            SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox));
            renewal.Gate.TrySetResult();

            while (true)
            {
                using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(client.GetStream()).WaitAsync(TimeSpan.FromSeconds(10));
                string? type = frame.RootElement.GetProperty("type").GetString();
                if (type == "credential-challenge")
                {
                    askedForCode = true;
                }
                else if (type == "auth-state")
                {
                    ending = frame.RootElement.GetProperty("data").Clone();
                    break;
                }
            }
            await ((Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask")).WaitAsync(TimeSpan.FromSeconds(10));
            linkGone = new FileInfo(reservedPath).LinkTarget is null;
        }
        finally
        {
            renewal.Gate.TrySetResult();
            if (new FileInfo(reservedPath).LinkTarget is not null) { File.Delete(reservedPath); }
            await commands.StopAsync();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
        }

        Assert.False(askedForCode, "a login on a full disk asked for a code");
        Assert.Equal("login-failed", ending.GetProperty("errorCode").GetString());
        string message = ending.GetProperty("message").GetString()!;
        Assert.StartsWith("Login failed: ", message, StringComparison.Ordinal);
        Assert.Contains("no space left on device", message, StringComparison.OrdinalIgnoreCase);
        Assert.False(ending.TryGetProperty("reasonCode", out _), ending.GetRawText());
        Assert.True(linkGone, "the symbolic link to /dev/full was left behind");
        Assert.False(File.Exists(reservedPath));
        Assert.Empty(xbox.SentTokens);
        Assert.Equal("daemon-login-saved", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    [Fact]
    public async Task NoReservedFileIsLeftAfterARenewalEndsAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        var problems = new List<string>();
        void CheckEmpty(string outcome)
        {
            string[] left = Directory.GetFiles(AppConfig.ConfigDir, "*.reserved");
            if (left.Length > 0)
            {
                problems.Add($"{outcome}: left {string.Join(", ", left.Select(Path.GetFileName))}");
            }
        }

        // Stored.
        using (var xbox = new RenewingXbox("out-stored-renewed"))
        {
            XboxAccountManager stored = LoadRunOut("out-stored");
            SelectedAppsEstimateTests.SetField(stored, "_client", new HttpClient(xbox));
            await stored.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));
            CheckEmpty("stored");
        }

        // Refused by Microsoft.
        using (var xbox = new RenewingXbox("unused"))
        {
            bool sawReserved = false;
            using var refusing = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, request =>
            {
                if (request.RequestUri!.Host == "login.live.com")
                {
                    sawReserved = Directory.GetFiles(AppConfig.ConfigDir, "*.reserved").Length == 1;
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"invalid_grant\"}") };
                }
                return null;
            });
            XboxAccountManager refused = LoadRunOut("out-refused");
            SelectedAppsEstimateTests.SetField(refused, "_client", new HttpClient(refusing));
            await Assert.ThrowsAsync<XboxLoginException>(() => refused.LoginAsync(interactive: false).WaitAsync(TimeSpan.FromSeconds(10)));
            if (!sawReserved) { problems.Add("refused-by-microsoft: no reserved file existed while Microsoft answered"); }
            CheckEmpty("refused-by-microsoft");
        }

        // Canceled while Microsoft answers (waits for the 5-second renewal limit to end).
        using (var held = new AccountRefreshTests.LoginHandler())
        using (var cts = new CancellationTokenSource())
        {
            XboxAccountManager canceled = LoadRunOut("out-canceled");
            SelectedAppsEstimateTests.SetField(canceled, "_client", new HttpClient(held));
            Task attempt = canceled.LoginAsync(interactive: false, cts.Token);
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool sawReserved = Directory.GetFiles(AppConfig.ConfigDir, "*.reserved").Length == 1;
            cts.Cancel();
            Exception? outcome = await Record.ExceptionAsync(() => attempt.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.IsAssignableFrom<OperationCanceledException>(outcome);
            if (!sawReserved) { problems.Add("canceled: no reserved file existed while Microsoft answered"); }
            CheckEmpty("canceled");
        }

        // Signed out while Microsoft answers.
        using (var held = new AccountRefreshTests.LoginHandler())
        {
            XboxAccountManager signedOut = LoadRunOut("out-logout");
            SelectedAppsEstimateTests.SetField(signedOut, "_client", new HttpClient(held));
            Task attempt = signedOut.LoginAsync();
            await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            bool sawReserved = Directory.GetFiles(AppConfig.ConfigDir, "*.reserved").Length == 1;
            lock (XboxAccountManager.StoreLock)
            {
                File.Delete(AccountPath);
                XboxAccountManager.ForgetSignIns();
            }
            held.Release.TrySetResult();
            Exception? outcome = await Record.ExceptionAsync(() => attempt.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.IsType<XboxLoginException>(outcome);
            if (!sawReserved) { problems.Add("sign-out: no reserved file existed while Microsoft answered"); }
            CheckEmpty("sign-out");
            if (File.Exists(AccountPath)) { problems.Add("sign-out: login file reappeared"); }
        }

        Assert.True(problems.Count == 0, string.Join("; ", problems));
    }

    private static string ReservedPathOf(XboxAccountManager account)
    {
        long signIn = (long)typeof(XboxAccountManager)
            .GetField("_signIn", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(account)!;
        return $"{AccountPath}.{signIn}.reserved";
    }

    private static string ReadInode(string path)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("stat -c %i \"$1\"");
        process.StartInfo.ArgumentList.Add("--");
        process.StartInfo.ArgumentList.Add(path);
        process.Start();
        string output = process.StandardOutput.ReadToEnd().Trim();
        string error = process.StandardError.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && output.Length > 0, $"stat failed for {path} ({process.ExitCode}): {error}");
        return output;
    }

    // A saved login whose Xbox tokens have run out.
    internal static XboxAccountManager LoadRunOut(string refreshToken)
    {
        XboxAccount account = SelectedAppsEstimateTests.CreateAccountManager().Account;
        account.RefreshToken = refreshToken;
        account.XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1);
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(account, SerializationContext.Default.XboxAccount));
        return SavedLoginOutlivesRefusedReadsTests.Load();
    }

    // One log in whose answer cannot be saved. Its session then ends as Shutdown ends it.
    internal static async Task FailToSaveTheRenewalAsync(XboxAccountManager account, RenewingXbox xbox)
    {
        bool refused = false;
        using var duringAnswer = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, request =>
        {
            if (request.RequestUri!.Host == "login.live.com" && !refused)
            {
                refused = true;
                SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            }
            return null;
        });
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(duringAnswer));
        account.Account.XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1);

        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (refused)
            {
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            }
        }

        Assert.IsAssignableFrom<IOException>(failure);
        account.ClearAccount();
    }

    /// <summary>
    /// Xbox with a library of three games. Records each package that was asked for, with the authorization of the request.
    /// </summary>
    private sealed class XboxWithGames(Action libraryRead, Action secondGameAskedFor)
        : DelegatingHandler(new CatalogHandler(["G1", "G2", "G3"], 1024))
    {
        public List<string> PackagesAskedFor { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri address = request.RequestUri!;
            if (address.AbsolutePath.Contains("titlehistory", StringComparison.Ordinal))
            {
                libraryRead();
            }
            else if (address.Query.Contains("bigIds=G2&", StringComparison.Ordinal))
            {
                secondGameAskedFor();
            }
            else if (!address.Query.Contains("bigIds=", StringComparison.Ordinal))
            {
                PackagesAskedFor.Add($"{address.Segments[^1]} {request.Headers.GetValues("Authorization").Single()}");
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// Microsoft and Xbox. Microsoft answers each sign-in request with the next of the given refresh tokens, and the
    /// refresh token of each request is recorded.
    /// </summary>
    internal sealed class RenewingXbox(params string[] refreshTokens) : DelegatingHandler(new AccountRefreshTests.LoginHandler())
    {
        public bool RefusesTheAccount { get; set; }

        public List<string> SentTokens { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "user.auth.xboxlive.com" && RefusesTheAccount)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"XErr\":2148916227}") };
            }
            if (request.RequestUri.Host != "login.live.com")
            {
                return await base.SendAsync(request, cancellationToken);
            }

            string form = await request.Content!.ReadAsStringAsync(cancellationToken);
            SentTokens.Add(QueryHelpers.ParseQuery(form).GetValueOrDefault("refresh_token").ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"access_token\":\"test-access\",\"refresh_token\":\"{refreshTokens[SentTokens.Count - 1]}\"}}")
            };
        }
    }
}

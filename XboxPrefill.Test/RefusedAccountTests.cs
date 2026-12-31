using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Models.Exceptions;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Xbox can refuse the account itself, for example after a ban, while Microsoft still renews its saved sign-in. The
/// daemon must then sign out and let the person sign in with another account.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class RefusedAccountTests
{
    [Theory]
    [InlineData("user.auth.xboxlive.com", "get-owned-games")]
    [InlineData("user.auth.xboxlive.com", "get-selected-apps-status")]
    [InlineData("xsts.auth.xboxlive.com", "get-owned-games")]
    [InlineData("xsts.auth.xboxlive.com", "get-selected-apps-status")]
    public async Task AnAccountXboxRefusesIsSignedOutAndTheNextSignInOffersACode(string refusingHost, string command)
    {
        using var logins = new AccountRefreshTests.LoginHandler();
        logins.Release.TrySetResult();
        using var xbox = new RefusedAccountHandler(logins, refusingHost);
        var presented = new LoginCancelTests.PresentRecorder();
        var account = new XboxAccountManager(AnsiConsole.Console, presented, xbox, () => { });
        XboxAccount saved = SelectedAppsEstimateTests.CreateAccountManager().Account;
        saved.XboxLiveExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        saved.UpdateExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(account, saved);
        using var clients = new HttpClientFactory(AnsiConsole.Console, account,
            new CatalogHandler(["OWNED"], 1024), new CatalogHandler(["OWNED"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["OWNED"]);
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
        SelectedAppsEstimateTests.SetField(commands, "_api", api);

        CommandResponse read = await commands.HandleCommandAsync(
            new CommandRequest { Id = "read", Type = command }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        StatusData status = Assert.IsType<StatusData>((await commands.HandleCommandAsync(
            new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None)).Data);
        Exception? signIn = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        List<string> problems = new List<string>();
        if (read.ErrorCode != "auth-lost" || !read.RequiresLogin)
        {
            problems.Add($"the read answered errorCode={read.ErrorCode ?? "null"}, requiresLogin={read.RequiresLogin}, error={read.Error}");
        }
        if (status.IsLoggedIn) { problems.Add("the daemon still says it is signed in"); }
        if (!presented.Presented.Task.IsCompleted) { problems.Add("the new sign-in offered no code"); }
        if (signIn != null) { problems.Add($"the new sign-in failed: {signIn.Message}"); }
        Assert.True(problems.Count == 0, string.Join("; ", problems));
        Assert.False(account.TokensAreExpired());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheQuestionAfterARefusedAccountNamesTheRefusal(bool hasSavedLogin)
    {
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        using var logins = new AccountRefreshTests.LoginHandler();
        logins.Release.TrySetResult();
        using var xbox = new RefusedAccountHandler(logins, "user.auth.xboxlive.com");
        int port = CacheStatusTests.GetUnusedTcpPort();
        await using var commands = new SocketCommandInterface(port);
        try
        {
            await commands.StartAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => ((System.Collections.IDictionary)SavedLoginOutlivesRefusedReadsTests.PrivateField(
                SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_socketServer"), "_clients")).Count == 1);
            var account = new XboxAccountManager(AnsiConsole.Console, (IXboxAuthProvider)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_authProvider"), xbox, () => { });
            if (hasSavedLogin)
            {
                XboxAccount saved = SelectedAppsEstimateTests.CreateAccountManager().Account;
                saved.XboxLiveExpiresAt = DateTime.UtcNow.AddMinutes(-1);
                typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(account, saved);
            }

            await account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));

            using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(client.GetStream()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("credential-challenge", frame.RootElement.GetProperty("type").GetString());
            JsonElement question = frame.RootElement.GetProperty("data");
            Assert.Equal("TESTCODE", question.GetProperty("userCode").GetString());
            Assert.True(question.TryGetProperty("reasonCode", out JsonElement reason) == hasSavedLogin, question.GetRawText());
            if (hasSavedLogin) { Assert.Equal("account-refused", reason.GetString()); }
        }
        finally
        {
            await commands.StopAsync();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
        }
    }

    // The answer says nothing about the account, and the refresh token sent before it is spent.
    [Theory]
    [InlineData("user.auth.xboxlive.com", false)]
    [InlineData("device.auth.xboxlive.com", false)]
    [InlineData("xsts.auth.xboxlive.com", false)]
    [InlineData("user.auth.xboxlive.com", true)]
    [InlineData("device.auth.xboxlive.com", true)]
    [InlineData("xsts.auth.xboxlive.com", true)]
    public async Task AnAnswerWithoutATokenIsAFailedRequestAndTheRenewedLoginIsSavedAsync(string host, bool handedOver)
    {
        using var folder = new SavedLoginOutlivesRefusedReadsTests();
        using var accounts = new SharedLoginFolderTests.XboxAccounts();
        accounts.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(accounts);
        using var xbox = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(accounts, request => request.RequestUri!.Host == host
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }
            : null);
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox, disposeHandler: false));
        Task codeAsked = ((LoginCancelTests.PresentRecorder)SavedLoginOutlivesRefusedReadsTests.PrivateField(account, "_authProvider")).Presented.Task;
        using var testEnd = new CancellationTokenSource();

        Task signIn = handedOver
            ? account.ImportAndLoginAsync(accounts.Handover("n"), "", testEnd.Token)
            : account.LoginAsync(interactive: true, testEnd.Token);
        await Task.WhenAny(signIn, codeAsked).WaitAsync(TimeSpan.FromSeconds(10));
        // A sign-in that asked for a code would wait 15 minutes for it.
        await testEnd.CancelAsync();
        Exception? failure = await Record.ExceptionAsync(() => signIn.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.False(codeAsked.IsCompleted, "The sign-in asked for another account.");
        Assert.IsType<HttpRequestException>(failure);
        Assert.Equal(handedOver ? "n.2.2" : "o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    [Fact]
    public async Task ARequestThatRunsOutOfTimeKeepsTheRenewedLoginOfAnImportAsync()
    {
        using var folder = new SavedLoginOutlivesRefusedReadsTests();
        using var accounts = new SharedLoginFolderTests.XboxAccounts();
        accounts.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(accounts);
        // An HttpClient reports its own time limit as a canceled task.
        using var xbox = new ApiAuthAndTimeoutTests.CatalogOverrideHandler(accounts, request =>
            request.RequestUri!.Host == "user.auth.xboxlive.com" ? throw new TaskCanceledException() : null);
        SelectedAppsEstimateTests.SetField(account, "_client", new HttpClient(xbox, disposeHandler: false));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => account.ImportAndLoginAsync(accounts.Handover("n"), "").WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal("n.2.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    [Fact]
    public async Task AnImportOfARefusedAccountLeavesTheEarlierLoginInTheFileAsync()
    {
        using var folder = new SavedLoginOutlivesRefusedReadsTests();
        using var accounts = new SharedLoginFolderTests.XboxAccounts { RefusedAccount = "n" };
        accounts.SaveLogin("o", TimeSpan.FromHours(8));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(accounts);

        await Assert.ThrowsAsync<XboxLoginException>(
            () => account.ImportAndLoginAsync(accounts.Handover("n"), "").WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal("o.1.1", SharedLoginFolderTests.SavedRefreshToken());
    }

    // A client takes a message about the refused account that follows the new sign-in's first message as the end of
    // that sign-in.
    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ALogInDuringTheRefusalMessageStartsOnceTheMessageIsOut(string command)
    {
        // With no saved account the sign-in asks Microsoft for a device code. That request, and the one a sent login
        // makes, goes to this listener, which closes it, so nothing leaves the machine.
        string accountPath = AppConfig.AccountSettingsStorePath;
        byte[]? originalAccount = File.Exists(accountPath) ? await File.ReadAllBytesAsync(accountPath) : null;
        File.Delete(accountPath);
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        IWebProxy originalProxy = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}");
        try
        {
            using var logins = new AccountRefreshTests.LoginHandler();
            logins.Release.TrySetResult();
            using var xbox = new RefusedAccountHandler(logins, "user.auth.xboxlive.com");
            var account = new XboxAccountManager(AnsiConsole.Console, new LoginCancelTests.PresentRecorder(), xbox, () => { });
            XboxAccount saved = SelectedAppsEstimateTests.CreateAccountManager().Account;
            saved.XboxLiveExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            saved.UpdateExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(account, saved);
            using var clients = new HttpClientFactory(AnsiConsole.Console, account,
                new CatalogHandler(["OWNED"], 1024), new CatalogHandler(["OWNED"], 1024));
            using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["OWNED"]);
            int port = CacheStatusTests.GetUnusedTcpPort();
            await using var commands = new SocketCommandInterface(port, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
            SelectedAppsEstimateTests.SetField(commands, "_api", api);
            var signInStart = new CacheStatusTests.LoginFailurePush.HeldLine("Starting: Initializing Xbox connection");
            SelectedAppsEstimateTests.SetField(SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_progress"), "_logSink", new DaemonLogSink(signInStart.Write));
            await commands.StartAsync();

            var connections = (System.Collections.IDictionary)SavedLoginOutlivesRefusedReadsTests.PrivateField(SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_socketServer"), "_clients");
            using var heldClient = new TcpClient();
            await heldClient.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => connections.Count == 1);
            object connected = connections.Values.Cast<object>().Single();
            var sendLock = (SemaphoreSlim)connected.GetType().GetProperty("SendLock")!.GetValue(connected)!;
            using var otherClient = new TcpClient();
            await otherClient.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => connections.Count == 2);

            // Holding one client's send lock keeps the message going out after the other client has it. Released well
            // inside the 4 s send deadline, which would close the held client.
            await sendLock.WaitAsync();
            bool held = true;
            try
            {
                Task<CommandResponse> read = commands.HandleCommandAsync(
                    new CommandRequest { Id = "read", Type = "get-owned-games" }, CancellationToken.None);
                using (JsonDocument refusal = await CacheStatusTests.ReadFrameAsync(otherClient.GetStream()).WaitAsync(TimeSpan.FromSeconds(2)))
                {
                    Assert.Equal("auth-required", refusal.RootElement.GetProperty("data").GetProperty("state").GetString());
                }

                Task<CommandResponse> signIn = commands.HandleCommandAsync(
                    command == "login" ? new CommandRequest { Id = "sign-in", Type = command } : DaemonCommandTests.EncryptedAutoLogin(),
                    CancellationToken.None);
                await Task.Delay(300);
                bool startedEarly = signIn.IsCompleted || signInStart.Entered.Task.IsCompleted;
                sendLock.Release();
                held = false;

                Assert.False(startedEarly, "The sign-in started before the message about the refused account reached every client.");
                Assert.Equal("auth-lost", (await read.WaitAsync(TimeSpan.FromSeconds(5))).ErrorCode);
                CommandResponse started = await signIn.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(started.Success, started.Error);
                await signInStart.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                using JsonDocument heldFirst = await CacheStatusTests.ReadFrameAsync(heldClient.GetStream()).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("auth-required", heldFirst.RootElement.GetProperty("data").GetProperty("state").GetString());

                signInStart.Gate.TrySetResult();
                using TcpClient outgoing = await proxy.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
                using var reader = new StreamReader(outgoing.GetStream());
                Assert.Equal("CONNECT login.live.com:443 HTTP/1.1", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                if (held) { sendLock.Release(); }
                signInStart.Gate.TrySetResult();
                proxy.Stop();
            }
            await commands.HandleCommandAsync(new CommandRequest { Id = "cancel", Type = "cancel-login" }, CancellationToken.None);
            await ((Task)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_loginTask")).WaitAsync(TimeSpan.FromSeconds(10));
            await commands.StopAsync();
        }
        finally
        {
            HttpClient.DefaultProxy = originalProxy;
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
            if (originalAccount != null) { await File.WriteAllBytesAsync(accountPath, originalAccount); }
            else { File.Delete(accountPath); }
        }
    }

    // Refuses the saved account at one address, until a sign-in with a device code brings another account.
    private sealed class RefusedAccountHandler(HttpMessageHandler inner, string refusingHost) : DelegatingHandler(inner)
    {
        private bool _otherAccount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == refusingHost && !_otherAccount)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"Identity":"0","XErr":2148916227,"Message":"","Redirect":""}""")
                };
            }
            if (uri.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"device_code":"test-device","user_code":"TESTCODE","verification_uri":"https://www.microsoft.com/link","interval":1,"expires_in":900}""")
                };
            }
            if (uri.Host == "login.live.com")
            {
                string form = await request.Content!.ReadAsStringAsync(cancellationToken);
                _otherAccount |= form.Contains("device_code=", StringComparison.Ordinal);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}

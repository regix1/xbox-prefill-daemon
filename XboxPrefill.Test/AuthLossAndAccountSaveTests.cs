using System.Net;
using System.Reflection;
using System.Text.Json;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

[Collection("XboxAccountFile")]
public sealed class AuthLossAndAccountSaveTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private readonly byte[]? _originalKeyBytes;
    private readonly bool _accountFileExisted;
    private readonly string? _originalAccountContent;

    public AuthLossAndAccountSaveTests()
    {
        _originalKeyBytes = File.Exists(KeyPath) ? File.ReadAllBytes(KeyPath) : null;
        _accountFileExisted = File.Exists(AccountPath);
        _originalAccountContent = _accountFileExisted ? File.ReadAllText(AccountPath) : null;
    }

    public void Dispose()
    {
        if (_originalKeyBytes != null)
        {
            File.WriteAllBytes(KeyPath, _originalKeyBytes);
        }
        else
        {
            File.Delete(KeyPath);
        }

        if (_accountFileExisted && _originalAccountContent != null)
        {
            File.WriteAllText(AccountPath, _originalAccountContent);
        }
        else
        {
            File.Delete(AccountPath);
        }
    }

    [Fact]
    public async Task CommandRefusedByXboxLiveLogsOutExpiresTokensAndAnswersAuthLost()
    {
        CommandRequest[] commandsToCheck =
        [
            new CommandRequest { Id = "cmd-owned", Type = "get-owned-games" },
            new CommandRequest { Id = "cmd-cdn", Type = "get-cdn-info" },
            new CommandRequest
            {
                Id = "cmd-cache",
                Type = "check-cache-status",
                Parameters = new Dictionary<string, string>
                {
                    ["cachedApps"] = "[{\"appId\":\"OWNED\"}]"
                }
            }
        ];

        List<string> failures = new List<string>();
        foreach (CommandRequest request in commandsToCheck)
        {
            SeedUnexpiredAccount("saved-refresh-token");
            XboxPrefillApi api = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
            await api.InitializeAsync();

            XboxManager manager = (XboxManager)typeof(XboxPrefillApi)
                .GetField("_xboxManager", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(api)!;
            XboxAccountManager account = (XboxAccountManager)typeof(XboxManager)
                .GetField("_accountManager", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(manager)!;

            using UnauthorizedTitleHubHandler sharedHandler = new UnauthorizedTitleHubHandler();
            using CatalogHandler anonymousHandler = new CatalogHandler(["OWNED"], 1024);
            using HttpClientFactory clients = new HttpClientFactory(
                AnsiConsole.Console,
                account,
                sharedHandler,
                anonymousHandler);
            XboxApi xboxApi = new XboxApi(AnsiConsole.Console, clients);
            SelectedAppsEstimateTests.SetField(manager, "_httpClientFactory", clients);
            SelectedAppsEstimateTests.SetField(manager, "_xboxApi", xboxApi);
            SelectedAppsEstimateTests.SetField(manager, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));

            PrefillProtocol protocol = new PrefillProtocol(1, "1");
            await using SocketCommandInterface commands = new SocketCommandInterface(0, protocol, execute: null);
            SelectedAppsEstimateTests.SetField(commands, "_api", api);
            SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", true);

            CommandResponse response = await commands.HandleCommandAsync(request, CancellationToken.None);
            StatusData status = Assert.IsType<StatusData>(
                (await commands.HandleCommandAsync(
                    new CommandRequest { Id = "status", Type = "status" },
                    CancellationToken.None)).Data);
            XboxAccountManager reloaded = XboxAccountManager.LoadFromFile(
                AnsiConsole.Console,
                new LogoutClearsAccountTests.NeverCalledAuthProvider());

            List<string> problems = new List<string>();
            if (response.Success)
            {
                problems.Add("success=true");
            }
            if (response.ErrorCode != "auth-lost")
            {
                problems.Add($"errorCode={response.ErrorCode ?? "null"}");
            }
            if (status.IsLoggedIn)
            {
                problems.Add("isLoggedIn=true");
            }
            if (!reloaded.TokensAreExpired())
            {
                problems.Add("stored tokens remained unexpired");
            }
            if (!reloaded.HasRefreshToken)
            {
                problems.Add("stored refresh token was not preserved");
            }
            if (problems.Count > 0)
            {
                failures.Add($"{request.Type}: {string.Join(", ", problems)}");
            }
        }

        Assert.True(
            failures.Count == 0,
            "Commands refused with HTTP 401 did not log out, expire tokens, and answer auth-lost: "
                + string.Join("; ", failures));
    }

    [Fact]
    public async Task RefusedCommandPushesAuthRequiredOnceAndLogoutSendsNone()
    {
        SeedUnexpiredAccount("saved-refresh-token");
        XboxPrefillApi refusedApi = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        await refusedApi.InitializeAsync();
        XboxManager manager = (XboxManager)typeof(XboxPrefillApi)
            .GetField("_xboxManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(refusedApi)!;
        XboxAccountManager account = (XboxAccountManager)typeof(XboxManager)
            .GetField("_accountManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        using UnauthorizedTitleHubHandler sharedHandler = new UnauthorizedTitleHubHandler();
        using CatalogHandler anonymousHandler = new CatalogHandler(["OWNED"], 1024);
        using HttpClientFactory clients = new HttpClientFactory(AnsiConsole.Console, account, sharedHandler, anonymousHandler);
        XboxApi xboxApi = new XboxApi(AnsiConsole.Console, clients);
        SelectedAppsEstimateTests.SetField(manager, "_httpClientFactory", clients);
        SelectedAppsEstimateTests.SetField(manager, "_xboxApi", xboxApi);
        SelectedAppsEstimateTests.SetField(manager, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));

        int refusedPort = CacheStatusTests.GetUnusedTcpPort();
        await using SocketCommandInterface refusedCommands = new SocketCommandInterface(refusedPort, new PrefillProtocol(1, "1"), execute: null);
        object refusedServer = typeof(SocketCommandInterface)
            .GetField("_socketServer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(refusedCommands)!;
        SelectedAppsEstimateTests.SetField(refusedServer, "_sharedSecret", null);
        SelectedAppsEstimateTests.SetField(refusedCommands, "_api", refusedApi);
        SelectedAppsEstimateTests.SetField(refusedCommands, "_isLoggedIn", true);
        System.Collections.ICollection refusedClients = (System.Collections.ICollection)refusedServer.GetType()
            .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(refusedServer)!;

        List<string> authRequiredMessages = new List<string>();
        try
        {
            await refusedCommands.StartAsync();
            using System.Net.Sockets.TcpClient client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, refusedPort);
            await ConcurrentPrefillTests.WaitUntilAsync(() => refusedClients.Count == 1);
            System.Net.Sockets.NetworkStream stream = client.GetStream();

            CommandResponse refused = await refusedCommands.HandleCommandAsync(
                new CommandRequest { Id = "cmd-owned", Type = "get-owned-games" },
                CancellationToken.None);
            Assert.False(refused.Success);
            Assert.True(refused.RequiresLogin);
            Assert.Equal("auth-lost", refused.ErrorCode);

            CommandResponse second = await refusedCommands.HandleCommandAsync(
                new CommandRequest { Id = "cmd-owned-2", Type = "get-owned-games" },
                CancellationToken.None);
            Assert.True(second.RequiresLogin);

            using CancellationTokenSource readWindow = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try
            {
                while (true)
                {
                    using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(stream).WaitAsync(readWindow.Token);
                    JsonElement root = frame.RootElement;
                    if (root.GetProperty("type").GetString() != "auth-state") { continue; }
                    JsonElement stateEvent = root.GetProperty("data");
                    if (stateEvent.GetProperty("state").GetString() == "auth-required")
                    {
                        authRequiredMessages.Add(stateEvent.GetProperty("message").GetString()!);
                    }
                }
            }
            catch (OperationCanceledException) when (readWindow.IsCancellationRequested)
            {
            }
        }
        finally
        {
            await refusedCommands.StopAsync();
        }

        string pushedMessage = Assert.Single(authRequiredMessages);
        Assert.Contains("Xbox", pushedMessage, StringComparison.OrdinalIgnoreCase);

        SeedUnexpiredAccount("saved-refresh-token");
        XboxPrefillApi logoutApi = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        await logoutApi.InitializeAsync();
        int logoutPort = CacheStatusTests.GetUnusedTcpPort();
        await using SocketCommandInterface logoutCommands = new SocketCommandInterface(logoutPort, new PrefillProtocol(1, "1"), execute: null);
        object logoutServer = typeof(SocketCommandInterface)
            .GetField("_socketServer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(logoutCommands)!;
        SelectedAppsEstimateTests.SetField(logoutServer, "_sharedSecret", null);
        SelectedAppsEstimateTests.SetField(logoutCommands, "_api", logoutApi);
        SelectedAppsEstimateTests.SetField(logoutCommands, "_isLoggedIn", true);
        System.Collections.ICollection logoutClients = (System.Collections.ICollection)logoutServer.GetType()
            .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(logoutServer)!;

        List<string> logoutStates = new List<string>();
        try
        {
            await logoutCommands.StartAsync();
            using System.Net.Sockets.TcpClient client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, logoutPort);
            await ConcurrentPrefillTests.WaitUntilAsync(() => logoutClients.Count == 1);
            System.Net.Sockets.NetworkStream stream = client.GetStream();

            CommandResponse loggedOut = await logoutCommands.HandleCommandAsync(
                new CommandRequest { Id = "logout", Type = "logout" },
                CancellationToken.None);
            Assert.True(loggedOut.Success, loggedOut.Error);

            using CancellationTokenSource readWindow = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            try
            {
                while (true)
                {
                    using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(stream).WaitAsync(readWindow.Token);
                    JsonElement root = frame.RootElement;
                    if (root.GetProperty("type").GetString() == "auth-state")
                    {
                        logoutStates.Add(root.GetProperty("data").GetProperty("state").GetString()!);
                    }
                }
            }
            catch (OperationCanceledException) when (readWindow.IsCancellationRequested)
            {
            }
        }
        finally
        {
            await logoutCommands.StopAsync();
        }

        Assert.Empty(logoutStates);
    }

    // A log out cuts the request in flight. The estimate counts that as a game it could not size and goes on.
    [Theory]
    [InlineData("titlehistory")]
    [InlineData("bigIds=")]
    public async Task ReadRunningAcrossALogoutAnswersAuthLost(string heldRequest)
    {
        SeedUnexpiredAccount("saved-refresh-token");
        XboxPrefillApi api = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        await api.InitializeAsync();
        XboxManager manager = (XboxManager)typeof(XboxPrefillApi)
            .GetField("_xboxManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(api)!;
        XboxAccountManager account = (XboxAccountManager)typeof(XboxManager)
            .GetField("_accountManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        TaskCompletionSource held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using HeldCatalogHandler sharedHandler = new HeldCatalogHandler(heldRequest, held, release);
        using HeldCatalogHandler anonymousHandler = new HeldCatalogHandler(heldRequest, held, release);
        using HttpClientFactory clients = new HttpClientFactory(AnsiConsole.Console, account, sharedHandler, anonymousHandler);
        XboxApi xboxApi = new XboxApi(AnsiConsole.Console, clients);
        SelectedAppsEstimateTests.SetField(manager, "_httpClientFactory", clients);
        SelectedAppsEstimateTests.SetField(manager, "_xboxApi", xboxApi);
        SelectedAppsEstimateTests.SetField(manager, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));
        SelectedAppsEstimateTests.SetField(api, "_selectedAppsCache", new List<string> { "OWNED" });
        await using SocketCommandInterface commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), execute: null);
        SelectedAppsEstimateTests.SetField(commands, "_api", api);
        SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", true);

        Task<CommandResponse> read = commands.HandleCommandAsync(
            new CommandRequest { Id = "read", Type = "get-selected-apps-status", Parameters = new() { ["cachedApps"] = "[]" } },
            CancellationToken.None);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        CommandResponse loggedOut = await commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);
        Assert.True(loggedOut.Success, loggedOut.Error);
        release.TrySetResult();

        CommandResponse answer = await read.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(answer.Success);
        Assert.Equal("auth-lost", answer.ErrorCode);
        Assert.True(answer.RequiresLogin);
    }

    private sealed class HeldCatalogHandler(string heldRequest, TaskCompletionSource held, TaskCompletionSource release)
        : DelegatingHandler(new CatalogHandler(["OWNED"], 1024))
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsoluteUri.Contains(heldRequest, StringComparison.Ordinal))
            {
                held.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    internal static void SeedUnexpiredAccount(string refreshToken)
        => File.WriteAllText(AccountPath, JsonSerializer.Serialize(UnexpiredAccount(refreshToken), SerializationContext.Default.XboxAccount));

    internal static XboxAccount UnexpiredAccount(string refreshToken)
    {
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        return new XboxAccount
        {
            RefreshToken = refreshToken,
            RefreshTokenIssuedUtc = DateTime.UtcNow,
            DisplayName = "saved-gamertag",
            Xuid = "saved-xuid",
            DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
            XboxLiveToken = "valid-titlehub-token",
            XboxLiveUhs = "saved-uhs",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(12),
            UpdateToken = "valid-update-token",
            UpdateUhs = "saved-uhs",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(12)
        };
    }

    private sealed class UnauthorizedTitleHubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }
}

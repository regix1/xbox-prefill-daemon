using System.Net;
using System.Reflection;
using System.Text;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

[Collection("XboxAccountFile")]
public sealed class LogoutDuringCatalogReadTests : IDisposable
{
    private readonly string _accountPath = AppConfig.AccountSettingsStorePath;
    private readonly string _keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private readonly bool _accountExisted;
    private readonly byte[]? _originalAccount;
    private readonly bool _keyExisted;
    private readonly byte[]? _originalKey;

    public LogoutDuringCatalogReadTests()
    {
        _accountExisted = File.Exists(_accountPath);
        _originalAccount = _accountExisted ? File.ReadAllBytes(_accountPath) : null;
        _keyExisted = File.Exists(_keyPath);
        _originalKey = _keyExisted ? File.ReadAllBytes(_keyPath) : null;
    }

    public void Dispose()
    {
        RestoreOrDelete(_accountPath, _accountExisted, _originalAccount);
        RestoreOrDelete(_keyPath, _keyExisted, _originalKey);
    }

    [Fact(Timeout = 30_000)]
    public async Task LogoutDuringOwnedTitlesRead_RepliesAuthLostInsteadOfDisposedError()
    {
        AuthLossAndAccountSaveTests.SeedUnexpiredAccount("saved-refresh-token");
        using XboxPrefillApi api = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        await api.InitializeAsync();

        XboxManager manager = (XboxManager)typeof(XboxPrefillApi)
            .GetField("_xboxManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(api)!;
        XboxAccountManager account = (XboxAccountManager)typeof(XboxManager)
            .GetField("_accountManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new HeldTitleHubHandler(entered, release);
        using var clients = new HttpClientFactory(AnsiConsole.Console, account, handler, handler);
        XboxApi xboxApi = new XboxApi(AnsiConsole.Console, clients);
        SelectedAppsEstimateTests.SetField(manager, "_httpClientFactory", clients);
        SelectedAppsEstimateTests.SetField(manager, "_xboxApi", xboxApi);
        SelectedAppsEstimateTests.SetField(manager, "_manifestHandler", new ManifestHandler(AnsiConsole.Console, xboxApi));

        await using var commands = new SocketCommandInterface(0);
        SelectedAppsEstimateTests.SetField(commands, "_api", api);
        SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", true);

        try
        {
            Task<CommandResponse> read = commands.HandleCommandAsync(
                new CommandRequest { Id = "owned-1", Type = "get-owned-games" },
                CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            CommandResponse logout = await commands.HandleCommandAsync(
                new CommandRequest { Id = "logout-1", Type = "logout" },
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(logout.Success, logout.Error);

            release.TrySetResult();
            CommandResponse reply = await read.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(
                !reply.Success && reply.ErrorCode == "auth-lost" && reply.RequiresLogin,
                $"In-flight owned titles read after logout returned success={reply.Success}, errorCode={reply.ErrorCode ?? "<null>"}, requiresLogin={reply.RequiresLogin}, error={reply.Error}");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static void RestoreOrDelete(string path, bool existed, byte[]? content)
    {
        if (existed && content != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed class HeldTitleHubHandler(
        TaskCompletionSource entered,
        TaskCompletionSource release) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"titles":[]}""", Encoding.UTF8, "application/json")
            };
        }
    }
}

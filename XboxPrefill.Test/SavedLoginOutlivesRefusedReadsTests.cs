using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A Config folder or a key file the daemon cannot read for a moment is not a missing login or a broken key. Once it
/// can be read again, the saved Xbox login must still be there, and a new sign-in must not have replaced it.
///
/// A refused path is a link to itself: every open of it fails with "too many levels of symbolic links". Creating a link
/// needs no privilege off Windows, and the daemon ships on Linux.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class SavedLoginOutlivesRefusedReadsTests : IDisposable
{
    private const string SavedRefreshToken = "saved-refresh-token";

    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string Folder = AppConfig.ConfigDir;
    private static readonly string KeyPath = Path.Combine(Folder, "storage.key");
    private static readonly string OriginalFolder = Folder + ".original";

    public SavedLoginOutlivesRefusedReadsTests()
    {
        Directory.Move(Folder, OriginalFolder);
        Directory.CreateDirectory(Folder);
    }

    public void Dispose()
    {
        // A login that is only in memory would sign the next test in.
        lock (XboxAccountManager.StoreLock)
        {
            XboxAccountManager.ForgetSignIns();
        }
        Directory.Delete(Folder, recursive: true);
        Directory.Move(OriginalFolder, Folder);
    }

    [Fact]
    public async Task AConfigFolderRefusedAtASignInKeepsTheSavedLoginAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // A new install has no file, or no folder, and starts without a login.
        Assert.False(Load().HasRefreshToken);
        Directory.Delete(Folder, recursive: true);
        Assert.False(Load().HasRefreshToken);
        Directory.CreateDirectory(Folder);

        await CheckBothOrdersAsync("the Config folder", RefuseFolder, OpenFolder);
    }

    [Fact]
    public async Task AKeyFileRefusedAtASignInKeepsTheSavedLoginAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await CheckBothOrdersAsync("the key file", RefuseKey, OpenKey);
    }

    [Fact]
    public async Task AKeyFileWithBrokenContentIsReplacedAsync()
    {
        SaveLogin();
        File.WriteAllText(KeyPath, "not a key");

        XboxAccountManager session = Load();
        Assert.False(session.HasRefreshToken);
        await SignInAsync(session);

        Assert.Equal("test-refresh", Load().Account?.RefreshToken);
        Assert.Equal(32, Convert.FromBase64String(File.ReadAllText(KeyPath)).Length);
    }

    [Theory]
    [InlineData("login", "Login failed", true)]
    [InlineData("login", "Login failed", false)]
    [InlineData("provide-auto-login", "Auto-login failed", true)]
    [InlineData("provide-auto-login", "Auto-login failed", false)]
    public async Task ASignInThatCannotReadTheSavedLoginNamesItsReasonAsync(string command, string text, bool onlyTheKey)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SaveLogin();
        string refusal = "";
        JsonElement ending = await SignInEndingAsync(command, null, () =>
        {
            (onlyTheKey ? (Action)RefuseKey : RefuseFolder)();
            refusal = Record.Exception(() => File.ReadAllText(onlyTheKey ? KeyPath : AccountPath))!.Message;
        }, onlyTheKey ? OpenKey : OpenFolder);

        Assert.Equal("login-failed", ending.GetProperty("errorCode").GetString());
        Assert.Equal($"{text}: {refusal}", ending.GetProperty("message").GetString());
        Assert.True(ending.TryGetProperty("reasonCode", out JsonElement reason), ending.GetRawText());
        Assert.Equal("login-file-unreadable", reason.GetString());
        Assert.Equal(SavedRefreshToken, Load().Account?.RefreshToken);
    }

    // A plain store is read without the key, and its first save needs the key. A login handed over stays in memory then,
    // and the message says that the file still holds the earlier one, whose account it does not name.
    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ASaveThatFailsAtASignInStillSignsInAsync(string command)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SaveLogin();
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(Load().Account, SerializationContext.Default.XboxAccount));

        // The saved login is still good, so a log in sends nothing.
        using AccountRefreshTests.LoginHandler? microsoft = command == "login" ? null : new AccountRefreshTests.LoginHandler();
        JsonElement ending = await SignInEndingAsync(command, microsoft, RefuseKey, OpenKey);

        Assert.Equal("logged-in", ending.GetProperty("state").GetString());
        Assert.False(ending.TryGetProperty("errorCode", out _), ending.GetRawText());
        Assert.Equal(command == "login" ? null : "earlier-login-kept",
            ending.TryGetProperty("reasonCode", out JsonElement reason) ? reason.GetString() : null);
    }

    // Signs in as a connected client while a path is refused, and returns the pushed state that ends it. Microsoft is
    // null for a sign-in that ends before it asks.
    private static async Task<JsonElement> SignInEndingAsync(string command, AccountRefreshTests.LoginHandler? microsoft, Action refuse, Action open)
    {
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        int port = CacheStatusTests.GetUnusedTcpPort();
        await using var commands = new SocketCommandInterface(port);
        try
        {
            await commands.StartAsync();
            object server = PrivateField(commands, "_socketServer");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(
                () => ((System.Collections.IDictionary)PrivateField(server, "_clients")).Count == 1);

            refuse();
            try
            {
                CommandRequest request = command == "login"
                    ? new CommandRequest { Id = "sign-in", Type = command }
                    : DaemonCommandTests.EncryptedAutoLogin();
                if (microsoft is null)
                {
                    CommandResponse started = await commands.HandleCommandAsync(request, CancellationToken.None);
                    Assert.True(started.Success, started.Error);
                }
                else
                {
                    microsoft.Release.TrySetResult();
                    _ = await LateLoginSaveTests.StartRenewalAsync(commands, request, microsoft);
                }
                while (true)
                {
                    using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(client.GetStream()).WaitAsync(TimeSpan.FromSeconds(10));
                    if (frame.RootElement.GetProperty("type").GetString() == "auth-state")
                    {
                        return frame.RootElement.GetProperty("data").Clone();
                    }
                }
            }
            finally
            {
                open();
            }
        }
        finally
        {
            await commands.StopAsync();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
        }
    }

    internal static object PrivateField(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    // The new sign-in ends while the path is still refused, or after it can be read again.
    private static async Task CheckBothOrdersAsync(string refused, Action refuse, Action open)
    {
        var wrong = new List<string>();
        foreach (bool endsWhileRefused in new[] { true, false })
        {
            SaveLogin();
            XboxAccountManager? session = null;
            try
            {
                refuse();
                _ = Record.Exception(() => session = Load());
                if (endsWhileRefused)
                {
                    await SignInAsync(session);
                }
            }
            finally
            {
                open();
            }
            if (!endsWhileRefused)
            {
                await SignInAsync(session);
            }

            string? kept = Load().Account?.RefreshToken;
            if (kept != SavedRefreshToken)
            {
                wrong.Add($"{refused} can be read again (the new sign-in ended while it was refused: {endsWhileRefused}), "
                    + $"but the saved login '{SavedRefreshToken}' is gone: the daemon now reads '{kept ?? "no login"}'");
            }
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    internal static XboxAccountManager Load()
        => XboxAccountManager.LoadFromFile(AnsiConsole.Console, new LoginCancelTests.PresentRecorder());

    // The daemon encrypts a plain store on its first read, which also creates the key file.
    internal static void SaveLogin()
    {
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(new XboxAccount
        {
            RefreshToken = SavedRefreshToken,
            DisplayName = "saved-gamertag",
            XboxLiveToken = "saved-titlehub-token",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(12),
            UpdateToken = "saved-update-token",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(12)
        }, SerializationContext.Default.XboxAccount));
        Assert.Equal(SavedRefreshToken, Load().Account?.RefreshToken);
    }

    // A session with a login reuses it. One without a login shows the person a code, and Microsoft accepts it.
    internal static async Task SignInAsync(XboxAccountManager? session)
    {
        if (session is null)
        {
            return;
        }

        using var login = new AccountRefreshTests.LoginHandler();
        login.Release.TrySetResult();
        using var client = new HttpClient(new DeviceCodeHandler(login));
        SelectedAppsEstimateTests.SetField(session, "_client", client);
        _ = await Record.ExceptionAsync(() => session.LoginAsync().WaitAsync(TimeSpan.FromSeconds(20)));
    }

    internal static void RefuseFolder()
    {
        Directory.Move(Folder, Folder + ".moved");
        Directory.CreateSymbolicLink(Folder, Folder);
        AssertRefused(AccountPath);
    }

    internal static void OpenFolder()
    {
        File.Delete(Folder);
        Directory.Move(Folder + ".moved", Folder);
    }

    internal static void RefuseKey() => RefuseFile(KeyPath);

    // A link to itself stands in the file's place, and the real file beside it.
    internal static void RefuseFile(string path)
    {
        File.Move(path, path + ".moved");
        File.CreateSymbolicLink(path, path);
        AssertRefused(path);
    }

    // The link stands for the key file, so a daemon that deleted the link deleted the key.
    internal static void OpenKey()
    {
        if (new FileInfo(KeyPath).LinkTarget is null)
        {
            File.Delete(KeyPath + ".moved");
            return;
        }
        File.Delete(KeyPath);
        File.Move(KeyPath + ".moved", KeyPath);
    }

    private static void AssertRefused(string path)
    {
        Exception? refusal = Record.Exception(() => File.ReadAllText(path));
        Assert.False(refusal is null or FileNotFoundException or DirectoryNotFoundException,
            $"{path} reads as present or missing instead of refused ({refusal?.GetType().Name}), so this case proves nothing");
    }

    /// <summary>Hands out a sign-in code and leaves every other request to the login handler.</summary>
    private sealed class DeviceCodeHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"device_code\":\"test-device\",\"user_code\":\"TESTCODE\",\"verification_uri\":\"https://www.microsoft.com/link\",\"interval\":1,\"expires_in\":900}")
                })
                : base.SendAsync(request, cancellationToken);
    }
}

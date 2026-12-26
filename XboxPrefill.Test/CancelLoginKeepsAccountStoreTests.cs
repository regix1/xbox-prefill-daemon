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
public sealed class CancelLoginKeepsAccountStoreTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private static readonly FieldInfo LoginTaskField = typeof(SocketCommandInterface)
        .GetField("_loginTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private readonly bool _accountExisted;
    private readonly byte[]? _originalAccount;
    private readonly bool _keyExisted;
    private readonly byte[]? _originalKey;

    public CancelLoginKeepsAccountStoreTests()
    {
        _accountExisted = File.Exists(AccountPath);
        _originalAccount = _accountExisted ? File.ReadAllBytes(AccountPath) : null;
        _keyExisted = File.Exists(KeyPath);
        _originalKey = _keyExisted ? File.ReadAllBytes(KeyPath) : null;
    }

    public void Dispose()
    {
        RestoreOrDelete(AccountPath, _accountExisted, _originalAccount);
        RestoreOrDelete(KeyPath, _keyExisted, _originalKey);
    }

    [Fact(Timeout = 30_000)]
    public async Task CancelLoginKeepsSavedAccountStoreWhileLogoutAfterCancelErasesIt()
    {
        List<string> failures = new List<string>();

        (byte[] accountBytes, byte[] keyBytes) = SeedEncryptedAccount();
        await using (SocketCommandInterface commands = new SocketCommandInterface(0))
        {
            CacheStatusTests.LoginFailurePush.HeldLine held = HoldLoginStart(commands);
            try
            {
                CommandResponse started = await commands.HandleCommandAsync(
                    new CommandRequest { Id = "login", Type = "login" },
                    CancellationToken.None);
                Assert.True(started.Success, started.Error);
                await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Task loginTask = (Task)LoginTaskField.GetValue(commands)!;

                CommandResponse canceled = await commands.HandleCommandAsync(
                    new CommandRequest { Id = "cancel-login", Type = "cancel-login" },
                    CancellationToken.None);
                Assert.True(canceled.Success, canceled.Error);
                held.Gate.TrySetResult();
                await loginTask.WaitAsync(TimeSpan.FromSeconds(5));

                CheckKept("login canceled while starting", accountBytes, keyBytes, failures);
            }
            finally
            {
                held.Gate.TrySetResult();
            }
        }

        (accountBytes, keyBytes) = SeedEncryptedAccount();
        await using (SocketCommandInterface commands = new SocketCommandInterface(0))
        {
            CacheStatusTests.LoginFailurePush.HeldLine held = HoldLoginStart(commands);
            try
            {
                CommandResponse started = await commands.HandleCommandAsync(
                    DaemonCommandTests.EncryptedAutoLogin(),
                    CancellationToken.None);
                Assert.True(started.Success, started.Error);
                await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Task loginTask = (Task)LoginTaskField.GetValue(commands)!;

                CommandResponse canceled = await commands.HandleCommandAsync(
                    new CommandRequest { Id = "cancel-auto-login", Type = "cancel-login" },
                    CancellationToken.None);
                Assert.True(canceled.Success, canceled.Error);
                held.Gate.TrySetResult();
                await loginTask.WaitAsync(TimeSpan.FromSeconds(5));

                CheckKept("provide-auto-login canceled while starting", accountBytes, keyBytes, failures);
            }
            finally
            {
                held.Gate.TrySetResult();
            }
        }

        SeedEncryptedAccount();
        await using (SocketCommandInterface commands = new SocketCommandInterface(0))
        {
            CacheStatusTests.LoginFailurePush.HeldLine held = HoldLoginStart(commands);
            try
            {
                CommandResponse started = await commands.HandleCommandAsync(
                    new CommandRequest { Id = "login-before-logout", Type = "login" },
                    CancellationToken.None);
                Assert.True(started.Success, started.Error);
                await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Task loginTask = (Task)LoginTaskField.GetValue(commands)!;

                CommandResponse canceled = await commands.HandleCommandAsync(
                    new CommandRequest { Id = "cancel-then-logout", Type = "cancel-login" },
                    CancellationToken.None);
                Assert.True(canceled.Success, canceled.Error);

                CommandResponse loggedOut = await commands.HandleCommandAsync(
                    new CommandRequest { Id = "logout", Type = "logout" },
                    CancellationToken.None);
                Assert.True(loggedOut.Success, loggedOut.Error);

                // Simulate a late Save() that wrote credentials after logout erased disk and before the login task unwound.
                SeedEncryptedAccount();
                held.Gate.TrySetResult();
                await loginTask.WaitAsync(TimeSpan.FromSeconds(5));

                if (File.Exists(AccountPath) || File.Exists(KeyPath))
                {
                    failures.Add($"logout after cancel-login left accountExists={File.Exists(AccountPath)}, keyExists={File.Exists(KeyPath)}");
                }
            }
            finally
            {
                held.Gate.TrySetResult();
            }
        }

        Assert.True(
            failures.Count == 0,
            "Canceling an Xbox login deleted the saved account store or missed a later logout: " + string.Join("; ", failures));
    }

    internal static CacheStatusTests.LoginFailurePush.HeldLine HoldLoginStart(
        SocketCommandInterface commands, string line = "Starting: Initializing Xbox connection")
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        CacheStatusTests.LoginFailurePush.HeldLine held = new CacheStatusTests.LoginFailurePush.HeldLine(line);
        object progress = typeof(SocketCommandInterface).GetField("_progress", flags)!.GetValue(commands)!;
        progress.GetType().GetField("_logSink", flags)!.SetValue(progress, new DaemonLogSink(held.Write));
        return held;
    }

    private static void CheckKept(string caseName, byte[] accountBytes, byte[] keyBytes, List<string> failures)
    {
        bool accountExists = File.Exists(AccountPath);
        bool keyExists = File.Exists(KeyPath);
        if (!accountExists || !keyExists)
        {
            failures.Add($"{caseName}: accountExists={accountExists}, keyExists={keyExists}");
            return;
        }
        if (!File.ReadAllBytes(AccountPath).AsSpan().SequenceEqual(accountBytes)
            || !File.ReadAllBytes(KeyPath).AsSpan().SequenceEqual(keyBytes))
        {
            failures.Add($"{caseName}: saved account store bytes changed");
            return;
        }
        XboxAccountManager reloaded = XboxAccountManager.LoadFromFile(
            AnsiConsole.Console,
            new LogoutClearsAccountTests.NeverCalledAuthProvider());
        if (!reloaded.HasRefreshToken)
        {
            failures.Add($"{caseName}: stored refresh token missing");
        }
    }

    private static (byte[] AccountBytes, byte[] KeyBytes) SeedEncryptedAccount()
    {
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        XboxAccount saved = new XboxAccount
        {
            RefreshToken = "saved-refresh-token",
            RefreshTokenIssuedUtc = DateTime.UtcNow,
            DisplayName = "saved-gamertag",
            Xuid = "saved-xuid",
            DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
            XboxLiveToken = "expired-titlehub-token",
            XboxLiveUhs = "saved-uhs",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(-1),
            UpdateToken = "expired-update-token",
            UpdateUhs = "saved-uhs",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(-1)
        };
        string encrypted = TokenStorageEncryption.Encrypt(
            JsonSerializer.Serialize(saved, SerializationContext.Default.XboxAccount));
        File.WriteAllText(AccountPath, encrypted);
        return (File.ReadAllBytes(AccountPath), File.ReadAllBytes(KeyPath));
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
}

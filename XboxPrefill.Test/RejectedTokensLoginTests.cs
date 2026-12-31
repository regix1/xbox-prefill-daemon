using System.Diagnostics;
using System.Reflection;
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
/// Xbox Live can reject the saved tokens before their stored expiry (a revocation or a slow container clock).
/// The run then fails with auth-lost, and the next Log in must not hand back the same rejected tokens.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class RejectedTokensLoginTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private readonly bool _accountFileExisted;
    private readonly string? _originalAccountContent;

    public RejectedTokensLoginTests()
    {
        _accountFileExisted = File.Exists(AccountPath);
        _originalAccountContent = _accountFileExisted ? File.ReadAllText(AccountPath) : null;
    }

    public void Dispose()
    {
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
    public async Task LogInAfterXboxLiveRejectedTheTokensDoesNotReuseThem()
    {
        using var signer = XblRequestSigner.CreateNew();
        var saved = new XboxAccount
        {
            RefreshToken = "saved-refresh-token",
            RefreshTokenIssuedUtc = DateTime.UtcNow,
            DisplayName = "saved-gamertag",
            Xuid = "saved-xuid",
            DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
            XboxLiveToken = "rejected-titlehub-token",
            XboxLiveUhs = "saved-uhs",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(12),
            UpdateToken = "rejected-update-token",
            UpdateUhs = "saved-uhs",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(12)
        };
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(saved, SerializationContext.Default.XboxAccount));

        // The signed-in session: its stored tokens are unexpired, so it starts without any network call.
        var api = new XboxPrefillApi(new LogoutClearsAccountTests.NeverCalledAuthProvider());
        await api.InitializeAsync();
        Assert.True(api.IsInitialized);

        // The run's first Xbox Live request is answered 401/403, which the client raises as XboxLoginException.
        var protocol = new PrefillProtocol(1, "1");
        await using var commands = new SocketCommandInterface(0, protocol,
            (_, _) => throw new XboxLoginException("Xbox re-login required."));
        typeof(SocketCommandInterface).GetField("_api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(commands, api);
        var start = await commands.HandleCommandAsync(ConcurrentPrefillTests.Start("A", protocol), CancellationToken.None);
        Assert.True(start.Success, start.Error);
        var owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
            .GetField("_prefillOperation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(commands)!;
        await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);
        var ended = owner.GetOperation("A")!;
        Assert.Equal("failed", ended.State);
        Assert.Equal("auth-lost", ended.Reason);

        // The user presses Log in: the daemon builds a new session from the stored account and signs it in.
        // A refresh is answered at once with new tokens.
        using var http = new AccountRefreshTests.LoginHandler();
        http.Release.TrySetResult();
        var next = XboxAccountManager.LoadFromFile(AnsiConsole.Console, new LogoutClearsAccountTests.NeverCalledAuthProvider());
        var client = typeof(XboxAccountManager).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((HttpClient)client.GetValue(next)!).Dispose();
        client.SetValue(next, new HttpClient(http));
        await next.LoginAsync(interactive: false).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(next.TitleHubAuthorizationHeader != "XBL3.0 x=saved-uhs;rejected-titlehub-token",
            "Log in succeeded with the titlehub token Xbox Live had just rejected, so the next prefill fails auth-lost again.");
        Assert.True(next.UpdateAuthorizationHeader != "XBL3.0 x=saved-uhs;rejected-update-token",
            "Log in succeeded with the package token Xbox Live had just rejected, so the next prefill fails auth-lost again.");
    }

    [Fact]
    public void ExpireTokensDuringRefusedWriteStillMarksReloadedTokensExpired()
    {
        if (OperatingSystem.IsWindows()) { return; }

        const string refreshToken = "expired-on-refused-disk-refresh";
        using XblRequestSigner signer = XblRequestSigner.CreateNew();
        var saved = new XboxAccount
        {
            RefreshToken = refreshToken,
            RefreshTokenIssuedUtc = DateTime.UtcNow,
            DisplayName = "saved-gamertag",
            Xuid = "saved-xuid",
            DeviceKeyPkcs8 = signer.ExportPkcs8Base64(),
            XboxLiveToken = "rejected-titlehub-token",
            XboxLiveUhs = "saved-uhs",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(12),
            UpdateToken = "rejected-update-token",
            UpdateUhs = "saved-uhs",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(12)
        };
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(saved, SerializationContext.Default.XboxAccount));
        XboxAccountManager session = XboxAccountManager.LoadFromFile(
            AnsiConsole.Console,
            new LogoutClearsAccountTests.NeverCalledAuthProvider());
        Assert.False(session.TokensAreExpired());

        try
        {
            Exception? failure;
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            try
            {
                failure = Record.Exception(() => { session.ExpireTokens(); });
            }
            finally
            {
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            }

            Assert.IsAssignableFrom<IOException>(failure);
            XboxAccountManager next = XboxAccountManager.LoadFromFile(
                AnsiConsole.Console,
                new LogoutClearsAccountTests.NeverCalledAuthProvider());
            Assert.Equal(refreshToken, next.Account?.RefreshToken);
            Assert.True(next.TokensAreExpired());
        }
        finally
        {
            lock (XboxAccountManager.StoreLock)
            {
                XboxAccountManager.ForgetSignIns();
            }
        }
    }

    // A stop in the middle of a save must leave the earlier sign-in readable, so a save replaces the file. A second
    // name for the old file shows which one happened: it still holds the old content, whole.
    [Fact]
    public void ASaveNeverWritesOverTheAccountFile()
    {
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(new XboxAccount
        {
            RefreshToken = "saved-refresh-token",
            XboxLiveToken = "rejected-titlehub-token",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(12),
            UpdateToken = "rejected-update-token",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(12)
        }, SerializationContext.Default.XboxAccount));
        XboxAccountManager account = XboxAccountManager.LoadFromFile(AnsiConsole.Console, new LogoutClearsAccountTests.NeverCalledAuthProvider());
        string before = File.ReadAllText(AccountPath);
        string earlier = AccountPath + "." + Guid.NewGuid().ToString("N") + ".link";
        CreateHardLink(AccountPath, earlier);
        try
        {
            account.ExpireTokens();

            Assert.Equal(before, File.ReadAllText(earlier));
            XboxAccountManager next = XboxAccountManager.LoadFromFile(AnsiConsole.Console, new LogoutClearsAccountTests.NeverCalledAuthProvider());
            Assert.True(next.HasRefreshToken);
            Assert.Null(next.XstsExpiryUtc);
            Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, Path.GetFileName(AccountPath) + ".*.tmp"));
        }
        finally
        {
            File.Delete(earlier);
        }
    }

    private static void CreateHardLink(string existingFile, string linkPath)
    {
        ProcessStartInfo launch = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/H", linkPath, existingFile } }
            : new ProcessStartInfo("ln") { ArgumentList = { existingFile, linkPath } };
        launch.RedirectStandardError = true;
        using Process process = Process.Start(launch)
            ?? throw new InvalidOperationException("Could not start the hard link command.");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"The hard link command ended with exit code {process.ExitCode}: {stderr}");
    }
}

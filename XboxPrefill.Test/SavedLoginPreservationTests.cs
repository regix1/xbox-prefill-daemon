using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

[Collection("XboxAccountFile")]
public sealed class SavedLoginPreservationTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose()
    {
        lock (XboxAccountManager.StoreLock)
        {
            XboxAccountManager.ForgetSignIns();
        }
        _emptyConfig.Dispose();
    }

    [Fact]
    public async Task AFileReplacedDirectlyPreventsAnUnsavedRenewalFromWritingLaterAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new SavedLoginFileTests.RenewingXbox("replaced-directly-renewed");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        await using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await SavedLoginFileTests.FailToSaveTheRenewalAsync(
                SavedLoginFileTests.LoadRunOut("replaced-directly-saved"),
                xbox);
            SavedLoginOutlivesRefusedReadsTests.SaveLogin();
            Assert.Equal("saved-refresh-token", ReadSavedFileRefreshToken());

            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.Equal("saved-refresh-token", ReadSavedFileRefreshToken());
        }
        finally
        {
            await commands.StopAsync();
        }

        Assert.Equal("saved-refresh-token", ReadSavedFileRefreshToken());
    }

    [Theory]
    [InlineData("gamertag")]
    [InlineData("legacy-migration")]
    public async Task OptionalAccountSaveFailureKeepsValidSavedLoginAsync(string member)
    {
        if (OperatingSystem.IsWindows()) { return; }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        if (member == "gamertag")
        {
            XboxAccountManager account = SavedLoginOutlivesRefusedReadsTests.Load();
            account.Account!.DisplayName = null;
            account.Account.Xuid = "test-xuid";
            account.Account.XboxLiveUhs = "test-uhs";
            using var http = new AccountRefreshTests.LoginHandler();
            using var client = new HttpClient(http);
            SelectedAppsEstimateTests.SetField(account, "_client", client);

            Exception? failure;
            SavedLoginOutlivesRefusedReadsTests.RefuseKey();
            try
            {
                failure = await Record.ExceptionAsync(() => account.LoginAsync(interactive: false).WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally
            {
                SavedLoginOutlivesRefusedReadsTests.OpenKey();
            }

            Assert.True(failure is null, $"LoginAsync failed when saving the gamertag failed: {failure?.GetType().Name}: {failure?.Message}");
            Assert.Equal("RefreshPlayer", account.DisplayName);
            Assert.False(account.TokensAreExpired());
            return;
        }

        string plainJson = JsonSerializer.Serialize(new XboxAccount
        {
            RefreshToken = "saved-refresh-token",
            DisplayName = "saved-gamertag",
            XboxLiveToken = "saved-titlehub-token",
            XboxLiveExpiresAt = DateTime.UtcNow.AddHours(12),
            UpdateToken = "saved-update-token",
            UpdateExpiresAt = DateTime.UtcNow.AddHours(12)
        }, SerializationContext.Default.XboxAccount);
        File.WriteAllText(AccountPath, plainJson);

        XboxAccountManager? loaded = null;
        Exception? migrationFailure;
        SavedLoginOutlivesRefusedReadsTests.RefuseKey();
        try
        {
            migrationFailure = Record.Exception(() => loaded = SavedLoginOutlivesRefusedReadsTests.Load());
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenKey();
        }

        Assert.True(migrationFailure is null, $"LoadFromFile failed when encrypting a plain login file failed: {migrationFailure?.GetType().Name}: {migrationFailure?.Message}");
        Assert.Equal("saved-refresh-token", loaded?.Account?.RefreshToken);
        Assert.Equal("saved-gamertag", loaded?.Account?.DisplayName);
    }

    private static string? ReadSavedFileRefreshToken()
    {
        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        if (!File.Exists(AccountPath) || !File.Exists(keyPath))
        {
            return null;
        }
        string raw = File.ReadAllText(AccountPath).Trim();
        string json = TokenStorageEncryption.IsEncrypted(raw) ? TokenStorageEncryption.Decrypt(raw) : raw;
        return JsonSerializer.Deserialize(json, SerializationContext.Default.XboxAccount)?.RefreshToken;
    }
}

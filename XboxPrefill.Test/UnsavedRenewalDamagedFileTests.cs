using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

[Collection("XboxAccountFile")]
public sealed class UnsavedRenewalDamagedFileTests : IDisposable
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
    public async Task UnsavedRenewalReplacesDamagedFileWhenClockAdvancesAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new SavedLoginFileTests.RenewingXbox("damaged-renewed");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        await using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await SavedLoginFileTests.FailToSaveTheRenewalAsync(
                SavedLoginFileTests.LoadRunOut("damaged-saved"),
                xbox);
            File.WriteAllBytes(AccountPath, new byte[64]);

            clock.Advance(TimeSpan.FromSeconds(60));

            lock (XboxAccountManager.StoreLock)
            {
                XboxAccountManager.ForgetSignIns();
            }
            Assert.Equal("damaged-renewed", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
        }
        finally
        {
            await commands.StopAsync();
        }
    }
}

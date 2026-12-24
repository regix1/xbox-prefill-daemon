using XboxPrefill.Api;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// The file with the saved login when its disk refuses a delete or left it full of zero bytes. Every test starts with an
/// empty Config folder.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class SavedLoginFileTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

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
}

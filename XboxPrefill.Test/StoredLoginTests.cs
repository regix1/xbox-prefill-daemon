using System.Reflection;
using System.Text;
using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// What happens to the login a container saved when its file is damaged, and when it cannot be deleted. Every test starts
/// with an empty Config folder.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class StoredLoginTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    // A container stopped during a save can leave the first part of its login file, in either of the two formats.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACutOffLoginFileStillLetsAPersonSignInAsync(bool encrypted)
    {
        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        byte[] whole = encrypted
            ? File.ReadAllBytes(AccountPath)
            : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                SavedLoginOutlivesRefusedReadsTests.Load().Account, SerializationContext.Default.XboxAccount));
        var failed = new List<string>();
        for (int length = 0; length < whole.Length; length++)
        {
            File.WriteAllBytes(AccountPath, whole[..length]);
            Exception? failure = Record.Exception(() => Assert.False(SavedLoginOutlivesRefusedReadsTests.Load().HasRefreshToken));
            if (failure is not null)
            {
                failed.Add($"{length} bytes: {failure.GetType().Name}");
            }
        }
        Assert.True(failed.Count == 0,
            $"{failed.Count} of {whole.Length} cut-off login files (encrypted: {encrypted}) end the sign-in before its first "
            + $"question, for example {string.Join(", ", failed.Take(3))}");

        File.WriteAllBytes(AccountPath, whole[..^1]);
        await SavedLoginOutlivesRefusedReadsTests.SignInAsync(SavedLoginOutlivesRefusedReadsTests.Load());
        Assert.Equal("test-refresh", SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken);
    }

    // A save writes a file beside the login file and then moves it there. The lock stands for a save under way.
    [Fact]
    public async Task ALogOutDeletesNoLoginFileDuringASaveAsync()
    {
        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        object storeLock = typeof(XboxAccountManager)
            .GetField("StoreLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        await using var commands = new SocketCommandInterface(0);
        Task<CommandResponse> answer;
        bool deletedDuringTheSave;
        lock (storeLock)
        {
            answer = Task.Run(() => commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None));
            deletedDuringTheSave = SpinWait.SpinUntil(() => !File.Exists(AccountPath), TimeSpan.FromSeconds(1));
        }
        CommandResponse loggedOut = await answer.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(deletedDuringTheSave, "the log out deleted the login file while a sign-in was saving its login");
        Assert.True(loggedOut.Success, loggedOut.Error);
        Assert.False(File.Exists(AccountPath));
    }

    [Fact]
    public async Task LogOutFailsWhileTheSavedLoginCannotBeDeletedAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        await using var commands = new SocketCommandInterface(0);
        SelectedAppsEstimateTests.SetField(commands, "_isLoggedIn", true);
        var logout = new CommandRequest { Id = "logout", Type = "logout" };

        CommandResponse refused;
        try
        {
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            refused = await commands.HandleCommandAsync(logout, CancellationToken.None);
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        string? kept = SavedLoginOutlivesRefusedReadsTests.Load().Account?.RefreshToken;
        Assert.Equal("saved-refresh-token", kept);
        Assert.False(refused.Success,
            $"Log out answered '{refused.Message}', but the login '{kept}' is still on the disk and signs in again");
        CommandResponse status = await commands.HandleCommandAsync(new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn, "a log out that failed signed the container out");

        CommandResponse deleted = await commands.HandleCommandAsync(logout, CancellationToken.None);
        Assert.True(deleted.Success, deleted.Error);
        Assert.False(File.Exists(AccountPath));

        // Nothing saved, with or without the folder, is no failure.
        Assert.True((await commands.HandleCommandAsync(logout, CancellationToken.None)).Success);
        Directory.Delete(AppConfig.ConfigDir, recursive: true);
        CommandResponse withoutFolder = await commands.HandleCommandAsync(logout, CancellationToken.None);
        Directory.CreateDirectory(AppConfig.ConfigDir);
        Assert.True(withoutFolder.Success, withoutFolder.Error);
    }
}

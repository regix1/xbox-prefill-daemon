using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// A Config folder that refuses the list of chosen games must not refuse the choice itself: the daemon holds it in memory,
/// and the newest choice counts, also when it is empty.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class ChosenGamesWithoutASaveTests : IDisposable
{
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose()
    {
        SharedLoginFolderTests.OpenRefusedFolder();
        _emptyConfig.Dispose();
    }

    // The whole folder is refused, or only the save is, and then the older list can still be read.
    [Theory]
    [InlineData(true, typeof(IOException))]
    [InlineData(false, typeof(UnauthorizedAccessException))]
    public async Task AChoiceThatCannotBeSavedIsAcceptedAndReadBackAsync(bool wholeFolder, Type refusal)
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var xbox = new CatalogHandler(["OWNED"], 1024);
        await using SocketCommandInterface commands = ConnectedDaemon.SignedIn(
            0, SelectedAppsEstimateTests.CreateAccountManager(), xbox, (_, _) => Task.CompletedTask);
        Assert.Equal("accepted, read back: saved-before", await ChooseAsync(commands, "saved-before"));
        // A save writes this file first. A folder in its place refuses only the save.
        string newList = AppConfig.UserSelectedAppsPath + ".tmp";
        if (wholeFolder)
        {
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        }
        else
        {
            Directory.CreateDirectory(newList);
        }
        Assert.IsAssignableFrom(refusal, Record.Exception(() => File.WriteAllText(newList, "[]")));

        string[] answers =
        [
            await ChooseAsync(commands, "first", "second"),
            await ChooseAsync(commands),
            await ChooseAsync(commands, "third")
        ];

        string[] expected = ["accepted, read back: first,second", "accepted, read back: ", "accepted, read back: third"];
        Assert.True(expected.SequenceEqual(answers), "two games, no games and one game were chosen, and the daemon answered:\n" + string.Join("\n", answers));
    }

    // Sends the choice as the manager does, then asks for the chosen games.
    private static async Task<string> ChooseAsync(SocketCommandInterface commands, params string[] games)
    {
        CommandResponse chosen = await commands.HandleCommandAsync(new CommandRequest
        {
            Id = "choose",
            Type = "set-selected-apps",
            Parameters = new() { ["appIds"] = JsonSerializer.Serialize(games) }
        }, CancellationToken.None);
        CommandResponse read = await commands.HandleCommandAsync(
            new CommandRequest { Id = "read", Type = "get-selected-apps" }, CancellationToken.None);
        string list = read.Success ? string.Join(",", Assert.IsType<List<string>>(read.Data)) : $"refused, {read.Error}";
        return $"{(chosen.Success ? "accepted" : $"refused, {chosen.Error}")}, read back: {list}";
    }
}

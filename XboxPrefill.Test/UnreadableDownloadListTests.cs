using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// The container cannot read its list of finished games. That stops no sign-in and no download, and the list is never
/// replaced by a new one that lacks its entries. The unreadable list is a link to itself, as in
/// <see cref="SavedLoginOutlivesRefusedReadsTests"/>, and the real file stands beside it.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class UnreadableDownloadListTests : IDisposable
{
    private static readonly string ListPath = AppConfig.SuccessfullyDownloadedAppsPath;

    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly bool _previousSkip = AppConfig.SkipDownloads;

    public UnreadableDownloadListTests() => File.WriteAllText(ListPath, """{"finished-before":["1"]}""");

    public void Dispose()
    {
        AppConfig.SkipDownloads = _previousSkip;
        _emptyConfig.Dispose();
    }

    // A sign-in makes the manager with its handlers before it sends anything to Microsoft.
    [Fact]
    public async Task ASignInAndADownloadDoNotNeedTheListAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        RefuseTheList();
        using (new XboxManager(AnsiConsole.Console, new DownloadArguments(), new LogoutClearsAccountTests.NeverCalledAuthProvider())) { }

        // The chunks go to the cache at port 80, which a test cannot serve; the run finishes its games all the same.
        AppConfig.SkipDownloads = true;
        using var packages = new CatalogHandler(["G1"], 1024);
        using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(), packages, packages);
        XboxManager session = TopFallbackCountTests.CreateSession(clients, ListPath);
        using var budget = new RequestBudget(1);
        var run = new PrefillRun("run", new PrefillProtocol(1), new RunOptions { AppIds = ["G1"], MaxConcurrency = 1 },
            budget, new ItemClaims(), NullProgress.Instance);

        await session.DownloadMultipleAppsAsync(run, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("completed", Assert.Single(run.Progress.GetPage().Items).Result);
        OpenTheList();
        Assert.Equal("""{"finished-before":["1"]}""", File.ReadAllText(ListPath));
    }

    [Fact]
    public void AFinishedGameNeverReplacesTheListAndIsAddedOnceItCanBeRead()
    {
        if (OperatingSystem.IsWindows()) { return; }

        byte[] before = File.ReadAllBytes(ListPath);
        RefuseTheList();
        var list = new AppInfoHandler(AnsiConsole.Console);
        var finished = new AppInfo { AppId = "G1", BuildVersion = "revision-1" };

        IOException refused = Assert.ThrowsAny<IOException>(() => list.MarkDownloadAsSuccessful(finished));

        Assert.Contains(ListPath, refused.Message, StringComparison.Ordinal);
        OpenTheList();
        Assert.Equal(before, File.ReadAllBytes(ListPath));
        list.MarkDownloadAsSuccessful(finished);
        var reread = new AppInfoHandler(AnsiConsole.Console);
        Assert.True(reread.AppIsUpToDate(finished));
        Assert.True(reread.AppIsUpToDate(new AppInfo { AppId = "finished-before", BuildVersion = "1" }));
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.tmp"));
    }

    private static void RefuseTheList()
    {
        File.Move(ListPath, ListPath + ".moved");
        File.CreateSymbolicLink(ListPath, ListPath);
    }

    // The link stands for the list, so a daemon that replaced the link replaced the list.
    private static void OpenTheList()
    {
        Assert.NotNull(new FileInfo(ListPath).LinkTarget);
        File.Delete(ListPath);
        File.Move(ListPath + ".moved", ListPath);
    }
}

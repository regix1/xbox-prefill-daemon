using XboxPrefill.Handlers;
using XboxPrefill.Models;
using XboxPrefill.Api;
using LancachePrefill.Common;

namespace XboxPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class CacheCommitTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationAfterPreparationRefusesMarkerAndSuccess(bool chooseTerminal)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "success.json");
        using var budget = new RequestBudget(1);
        var run = CreateRun(budget);
        var app = new AppInfo { AppId = "A", BuildVersion = "1" };
        var replacementCalls = 0;
        var handler = new AppInfoHandler(path, (source, target) =>
        {
            replacementCalls++;
            File.Move(source, target, true);
        }, () =>
        {
            run.Progress.MarkCanceling();
            if (chooseTerminal) run.Progress.TryChooseTerminal("canceled");
        });
        try
        {
            Assert.False(handler.MarkDownloadAsSuccessful(app, run,
                new AppDownloadInfo { AppId = "A", TotalBytes = 8 }, CancellationToken.None));
            Assert.Equal(0, replacementCalls);
            Assert.False(File.Exists(path));
            Assert.Null(handler.AppIsUpToDate(app));
            Assert.Equal(0, run.Progress.Snapshot.CompletedApps);
            Assert.Null(run.Progress.GetPage().Items.Single().Result);
            Assert.Empty(directory.GetFiles());
        }
        finally { directory.Delete(); }
    }

    [Fact]
    public async Task MarkerCommitPrecedesContendingCancellationAndRetainsItemSuccess()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "success.json");
        using var budget = new RequestBudget(1);
        var run = CreateRun(budget);
        var app = new AppInfo { AppId = "A", BuildVersion = "1" };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var handler = new AppInfoHandler(path, (source, target) =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            File.Move(source, target, true);
        });
        Task<bool>? commit = null;
        Task<bool>? cancel = null;
        try
        {
            commit = Task.Run(() => handler.MarkDownloadAsSuccessful(app, run,
                new AppDownloadInfo { AppId = "A", TotalBytes = 8 }, CancellationToken.None));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancel = Task.Run(() =>
            {
                canceling.TrySetResult();
                return run.Progress.TryChooseTerminal("canceled");
            });
            await canceling.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(cancel.IsCompleted);
            release.Set();
            Assert.True(await commit.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(await cancel.WaitAsync(TimeSpan.FromSeconds(10)));
            await run.CompleteAsync();
            Assert.True(handler.AppIsUpToDate(app));
            Assert.False(handler.AppIsUpToDate(new AppInfo
            {
                AppId = app.AppId,
                BuildVersion = "other-version"
            }));
            Assert.Equal("completed", run.Progress.GetPage().Items.Single().Result);
            Assert.Equal(1, run.Progress.Snapshot.CompletedApps);
            Assert.Equal(8, run.Progress.Snapshot.BytesTransferred);
            Assert.Equal("canceled", run.Progress.Snapshot.State);
        }
        finally
        {
            release.Set();
            if (commit != null) await commit;
            if (cancel != null) await cancel;
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task StartReplyUsesRunningAndFinishedGamePagesAsCompleted()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "marker.json");
        var handler = new AppInfoHandler(path, (source, target) => File.Move(source, target, true));
        var protocol = new PrefillProtocol(1);
        await using var commands = new SocketCommandInterface(0, protocol, (run, token) =>
        {
            run.OnDownloadProgress(new DownloadProgressInfo { AppId = "A", BytesDownloaded = 8, TotalBytes = 8 });
            Assert.True(handler.MarkDownloadAsSuccessful(new AppInfo { AppId = "A", BuildVersion = "1" }, run,
                new AppDownloadInfo { AppId = "A", TotalBytes = 8 }, token));
            return Task.CompletedTask;
        });
        try
        {
            var reply = await commands.HandleCommandAsync(ConcurrentPrefillTests.Start("A", protocol), CancellationToken.None);
            Assert.True(reply.Success);
            var start = Assert.IsType<PrefillStart>(reply.Data);
            Assert.Equal("running", start.State);
            var owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface).GetField("_prefillOperation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(commands)!;
            var result = await owner.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(result.Exception);
            var page = owner.GetOperation("A", 0, 100)!;
            Assert.Equal("completed", page.Operation.State);
            Assert.Equal("completed", page.Items.Single().Result);
        }
        finally
        {
            await commands.StopAsync();
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task ReplacementFailureReachesRunFailureWithoutPublishingSuccess()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "success.json");
        var baseline = new AppInfo { AppId = "B", BuildVersion = "2" };
        var saved = new AppInfoHandler(path, (source, target) => File.Move(source, target, true));
        saved.MarkDownloadAsSuccessful(baseline);
        var original = File.ReadAllBytes(path);
        var failure = new IOException("Injected replacement failure");
        var handler = new AppInfoHandler(path, (_, _) => throw failure);
        var protocol = new PrefillProtocol(1);
        await using var commands = new SocketCommandInterface(0, protocol, (run, token) =>
        {
            run.OnDownloadProgress(new DownloadProgressInfo { AppId = "A", BytesDownloaded = 8, TotalBytes = 8 });
            handler.MarkDownloadAsSuccessful(new AppInfo { AppId = "A", BuildVersion = "1" }, run,
                new AppDownloadInfo { AppId = "A", TotalBytes = 8 }, token);
            return Task.CompletedTask;
        });
        try
        {
            Assert.True((await commands.HandleCommandAsync(ConcurrentPrefillTests.Start("A", protocol), CancellationToken.None)).Success);
            var owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface).GetField("_prefillOperation", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(commands)!;
            var result = await owner.WaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(failure, result.Exception);
            var page = owner.GetOperation("A", 0, 100)!;
            Assert.Equal("failed", page.Operation.State);
            Assert.Equal("cache-write-failed", page.Operation.Reason);
            Assert.Equal(0, page.Operation.CompletedApps);
            Assert.NotEqual("completed", page.Items.Single().Result);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Null(saved.AppIsUpToDate(new AppInfo { AppId = "A", BuildVersion = "1" }));
            Assert.Single(directory.GetFiles());
        }
        finally
        {
            await commands.StopAsync();
            File.Delete(path);
            directory.Delete();
        }
    }

    private static PrefillRun CreateRun(RequestBudget budget)
    {
        var run = new PrefillRun("run", new PrefillProtocol(1),
            new RunOptions { AppIds = new[] { "A" }, MaxConcurrency = 1 }, budget, new ItemClaims(), NullProgress.Instance);
        run.OnDownloadProgress(new DownloadProgressInfo { AppId = "A", BytesDownloaded = 8, TotalBytes = 8 });
        return run;
    }

    [Fact]
    public async Task DisjointCommitsMergeAndFailedReplacementPreservesTruth()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "success.json");
        try
        {
            var first = new AppInfoHandler(path, (source, target) => File.Move(source, target, true));
            var second = new AppInfoHandler(path, (source, target) => File.Move(source, target, true));
            var a = new AppInfo { AppId = "A", BuildVersion = "1" };
            var b = new AppInfo { AppId = "B", BuildVersion = "2" };
            await Task.WhenAll(Task.Run(() => first.MarkDownloadAsSuccessful(a)), Task.Run(() => second.MarkDownloadAsSuccessful(b)));
            Assert.True(first.AppIsUpToDate(a));
            Assert.True(first.AppIsUpToDate(b));
            var bytes = File.ReadAllBytes(path);
            var failed = new AppInfoHandler(path, (_, _) => throw new IOException("Injected replacement failure"));
            var c = new AppInfo { AppId = "C", BuildVersion = "3" };
            Assert.Throws<IOException>(() => failed.MarkDownloadAsSuccessful(c));
            Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Null(first.AppIsUpToDate(c));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData("{\"existing\":[\"1\"")]
    [InlineData("null")]
    [InlineData("")]
    public void ADamagedListIsEmptyNamedOnceAndReplacedByAGoodOne(string content)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("xbox-damaged-list-");
        string? previousLogFile = FileLogger.LogFilePath;
        string logFile = Path.Combine(directory.FullName, "app.log");
        FileLogger.LogFilePath = logFile;
        try
        {
            string path = Path.Combine(directory.FullName, "success.json");
            File.WriteAllText(path, content);
            var app = new AppInfo { AppId = "existing", BuildVersion = "1" };
            var handler = new AppInfoHandler(path, (source, target) => File.Move(source, target, true));

            Assert.Null(handler.AppIsUpToDate(app));
            handler.MarkDownloadAsSuccessful(app);

            Assert.Equal(2, File.ReadAllText(logFile).Split(path).Length);
            Assert.True(new AppInfoHandler(path, (source, target) => File.Move(source, target, true)).AppIsUpToDate(app));
            Assert.Equal(["app.log", "success.json"], directory.GetFiles().Select(file => file.Name).Order());
        }
        finally
        {
            FileLogger.LogFilePath = previousLogFile;
            directory.Delete(true);
        }
    }

    // A folder in the file's place refuses the read on every system, and File.Exists says that no file is there.
    [Fact]
    public void AListThatMayNotBeReadFailsWithTheReasonAndAMissingOneIsEmpty()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("xbox-refused-list-");
        try
        {
            string path = Path.Combine(directory.FullName, "success.json");
            Directory.CreateDirectory(path);
            int replaced = 0;
            AppInfoHandler Open(string file) => new(file, (_, _) => replaced++);
            var app = new AppInfo { AppId = "existing", BuildVersion = "1" };

            Exception read = Assert.ThrowsAny<Exception>(() => { Open(path).AppIsUpToDate(app); });
            Exception write = Assert.ThrowsAny<Exception>(() => Open(path).MarkDownloadAsSuccessful(app));

            Assert.Contains(path, read.Message, StringComparison.Ordinal);
            Assert.Contains(path, write.Message, StringComparison.Ordinal);
            Assert.Equal(0, replaced);
            Assert.Empty(directory.GetFiles());
            Assert.Null(Open(Path.Combine(directory.FullName, "missing.json")).AppIsUpToDate(app));
            Assert.Null(Open(Path.Combine(directory.FullName, "missing", "success.json")).AppIsUpToDate(app));
        }
        finally { directory.Delete(true); }
    }
}

using System.Reflection;
using System.Runtime.CompilerServices;
using LancachePrefill.Common.SelectAppsTui;
using Spectre.Console;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class SelectedAppsFileTests
{
    // The socket server answers clients at the same time, so a status read can meet a save of the selection.
    [Fact]
    public async Task ConcurrentSavesAndReads_NeverSeeAPartialList()
    {
        string path = AppConfig.UserSelectedAppsPath;
        string? previous = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        List<TuiAppInfo> first = Enumerable.Repeat("9NBLGGH4R315", 2000).Select(id => new TuiAppInfo(id, id) { IsSelected = true }).ToList();
        List<TuiAppInfo> second = Enumerable.Repeat("9PGW18NPBZV5", 3000).Select(id => new TuiAppInfo(id, id) { IsSelected = true }).ToList();
        XboxManager manager = CreateManager();
        manager.SetAppsAsSelected(first);
        try
        {
            Task[] workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                for (int round = 0; round < 200; round++)
                {
                    if (worker % 2 == 0)
                    {
                        manager.SetAppsAsSelected(round % 2 == 0 ? second : first);
                        continue;
                    }

                    List<string> read = manager.LoadPreviouslySelectedApps();
                    Assert.True(read.SequenceEqual(first.Select(app => app.AppId)) || read.SequenceEqual(second.Select(app => app.AppId)),
                        $"A read returned {read.Count} apps, which matches neither saved list.");
                }
            })).ToArray();

            await Task.WhenAll(workers);
        }
        finally
        {
            if (previous == null)
            {
                File.Delete(path);
            }
            else
            {
                await File.WriteAllTextAsync(path, previous);
            }
        }
    }

    [Fact]
    public async Task FailedSave_LeavesNoTempFile()
    {
        string path = AppConfig.UserSelectedAppsPath;
        string? previous = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        File.Delete(path);
        // A folder in the file's place fails the rename without touching file permissions.
        Directory.CreateDirectory(path);
        try
        {
            Assert.ThrowsAny<IOException>(() => CreateManager().SetAppsAsSelected(new List<TuiAppInfo> { new TuiAppInfo("9NBLGGH4R315", "9NBLGGH4R315") { IsSelected = true } }));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(path);
            if (previous != null)
            {
                await File.WriteAllTextAsync(path, previous);
            }
        }
    }

    // Saving and reading the selection use only the console and the fixed file path.
    private static XboxManager CreateManager()
    {
        var manager = (XboxManager)RuntimeHelpers.GetUninitializedObject(typeof(XboxManager));
        typeof(XboxManager).GetField("_ansiConsole", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(TextWriter.Null) }));
        return manager;
    }
}

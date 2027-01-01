using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LancachePrefill.Common.SelectAppsTui;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class SelectedAppsFileTests
{
    [Fact]
    public async Task MissingConfigFolder_ReadsAsEmptySelectionAsync()
    {
        await using StopSignalTests.DaemonProcess daemon = await StopSignalTests.DaemonProcess.StartAsync(WriteUnexpiredLogin);
        await daemon.WaitUntilListeningAsync();

        using Socket client = await ConnectAndLoginAsync(daemon.SocketPath);
        Directory.Delete(daemon.ConfigDir, recursive: true);

        using JsonDocument reply = await SendAndReadReplyAsync(client, "missing-folder", "get-selected-apps");
        Assert.True(reply.RootElement.GetProperty("success").GetBoolean(), reply.RootElement.GetRawText());
        Assert.Empty(reply.RootElement.GetProperty("data").EnumerateArray());
    }

    [Fact]
    public async Task UnreadableConfigFolder_ReportsAnErrorAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using StopSignalTests.DaemonProcess daemon = await StopSignalTests.DaemonProcess.StartAsync(WriteUnexpiredLogin);
        await daemon.WaitUntilListeningAsync();

        using Socket client = await ConnectAndLoginAsync(daemon.SocketPath);
        Directory.Delete(daemon.ConfigDir, recursive: true);
        Directory.CreateSymbolicLink(daemon.ConfigDir, daemon.ConfigDir);

        using JsonDocument reply = await SendAndReadReplyAsync(client, "unreadable-folder", "get-selected-apps");
        Assert.False(reply.RootElement.GetProperty("success").GetBoolean(),
            $"An unreadable Config folder returned success instead of an error: {reply.RootElement.GetRawText()}");
        Assert.False(string.IsNullOrWhiteSpace(reply.RootElement.GetProperty("error").GetString()),
            reply.RootElement.GetRawText());
    }

    private static void WriteUnexpiredLogin(string configDir)
    {
        string accountPath = Path.Combine(configDir, Path.GetFileName(AppConfig.AccountSettingsStorePath));
        XboxAccount account = AuthLossAndAccountSaveTests.UnexpiredAccount("saved-refresh-token");
        File.WriteAllText(accountPath, JsonSerializer.Serialize(account, SerializationContext.Default.XboxAccount));
    }

    private static async Task<Socket> ConnectAndLoginAsync(string socketPath)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await CacheStatusTests.WriteCommandAsync(stream, new CommandRequest { Id = "login", Type = "login" });

        DateTime limit = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < limit)
        {
            using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(stream).WaitAsync(TimeSpan.FromSeconds(10));
            if (frame.RootElement.TryGetProperty("type", out JsonElement type)
                && type.GetString() == "auth-state"
                && frame.RootElement.GetProperty("data").GetProperty("state").GetString() == "logged-in")
            {
                return socket;
            }
        }

        socket.Dispose();
        throw new TimeoutException("Daemon did not finish signing in with the unexpired saved login.");
    }

    private static async Task<JsonDocument> SendAndReadReplyAsync(Socket socket, string id, string commandType)
    {
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await CacheStatusTests.WriteCommandAsync(stream, new CommandRequest { Id = id, Type = commandType });

        DateTime limit = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < limit)
        {
            JsonDocument frame = await CacheStatusTests.ReadFrameAsync(stream).WaitAsync(TimeSpan.FromSeconds(10));
            if (frame.RootElement.TryGetProperty("id", out JsonElement replyId)
                && replyId.GetString() == id)
            {
                return frame;
            }
            frame.Dispose();
        }

        throw new TimeoutException($"Timed out waiting for reply to {commandType} ({id}).");
    }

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

    // A folder in the file's place refuses the save. The size estimate counts the newest choice all the same.
    [Fact]
    public async Task FailedSave_TheEstimateFollowsTheNewChoiceAsync()
    {
        using var emptyConfig = new SavedLoginOutlivesRefusedReadsTests();
        Directory.CreateDirectory(AppConfig.UserSelectedAppsPath);
        using var clients = new HttpClientFactory(AnsiConsole.Console, SelectedAppsEstimateTests.CreateAccountManager(),
            new CatalogHandler(["OWNED"], 1024), new CatalogHandler(["OWNED"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["chosen-before"]);
        var log = new SelectedAppsEstimateTests.WarningLog();
        SelectedAppsEstimateTests.SetField(api, "_progress", log);

        Assert.Null(Record.Exception(() => api.SetSelectedApps(["OWNED"])));
        SelectedAppsStatus one = await api.GetSelectedAppsStatusAsync([]);
        Assert.Null(Record.Exception(() => api.SetSelectedApps([])));
        SelectedAppsStatus none = await api.GetSelectedAppsStatusAsync([]);

        Assert.Equal("OWNED", Assert.Single(one.Apps).AppId);
        Assert.Equal(1024, one.TotalDownloadSize);
        Assert.Empty(none.Apps);
        Assert.Equal(2, log.Warnings.Count);
        Assert.All(log.Warnings, line => Assert.StartsWith("Failed to save the selected apps", line, StringComparison.Ordinal));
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

using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LancachePrefill.Common;
using XboxPrefill.Api;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class StopSignalTests
{
    [Fact]
    public async Task SigtermEndsTheDaemonWithExitCodeZeroAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using DaemonProcess daemon = await DaemonProcess.StartAsync();
        await daemon.WaitUntilListeningAsync();

        await SendSigtermAsync(daemon.Process.Id);
        using var exitLimit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Exception? waitFailure = await Record.ExceptionAsync(() => daemon.Process.WaitForExitAsync(exitLimit.Token));

        Assert.True(waitFailure is null, $"Daemon did not exit within 10 seconds after SIGTERM.\n{daemon.Logs}");
        Assert.True(daemon.Process.ExitCode == 0,
            $"Expected exit code 0 after SIGTERM, got {daemon.Process.ExitCode}.\n{daemon.Logs}");
    }

    [Fact]
    public async Task SecondSigtermDuringStopDoesNoHarmAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        await using DaemonProcess daemon = await DaemonProcess.StartAsync();
        await daemon.WaitUntilListeningAsync();

        await SendSigtermAsync(daemon.Process.Id);
        if (!daemon.Process.HasExited)
        {
            await SendSigtermAsync(daemon.Process.Id, ignoreFailure: true);
        }

        using var exitLimit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Exception? waitFailure = await Record.ExceptionAsync(() => daemon.Process.WaitForExitAsync(exitLimit.Token));

        Assert.True(waitFailure is null, $"Daemon did not exit within 10 seconds after two SIGTERMs.\n{daemon.Logs}");
        Assert.True(daemon.Process.ExitCode == 0,
            $"Expected exit code 0 after two SIGTERMs, got {daemon.Process.ExitCode}.\n{daemon.Logs}");
    }

    [Fact]
    public async Task StopAndDisposeFinishWithinSevenSecondsWhenPrefillAndCommandHangAsync()
    {
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        var prefillEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commandEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protocol = new PrefillProtocol(1, "1");
        int port = CacheStatusTests.GetUnusedTcpPort();
        await using var commands = new SocketCommandInterface(port, protocol, async (_, _) =>
        {
            prefillEntered.TrySetResult();
            await release.Task;
        });
        try
        {
            await commands.StartAsync();
            var server = (SocketServer)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_socketServer");
            Func<CommandRequest, CancellationToken, Task<CommandResponse>> original = server.OnCommand!;
            server.OnCommand = async (request, token) =>
            {
                if (request.Type == "status")
                {
                    commandEntered.TrySetResult();
                    await release.Task;
                }
                return await original(request, token);
            };

            CommandResponse started = await commands.HandleCommandAsync(
                ConcurrentPrefillTests.Start("stuck-prefill", protocol),
                CancellationToken.None);
            Assert.True(started.Success, started.Error);
            await prefillEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            using var client = new TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
            await WriteFrameAsync(client.GetStream(), new CommandRequest { Id = "stuck-status", Type = "status" });
            await commandEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Stopwatch timer = Stopwatch.StartNew();
            Task stopAndDispose = Task.Run(async () =>
            {
                await commands.StopAsync();
                await commands.DisposeAsync();
            });
            await stopAndDispose.WaitAsync(TimeSpan.FromSeconds(7));
            timer.Stop();

            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(7),
                $"StopAsync and DisposeAsync took {timer.Elapsed.TotalSeconds:F2}s instead of under 7s.");
        }
        finally
        {
            release.TrySetResult();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
        }
    }

    internal static async Task SendSigtermAsync(int processId, bool ignoreFailure = false)
    {
        using Process killer = Process.Start(new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", $"kill -TERM {processId}" },
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Could not start /bin/sh to send SIGTERM.");
        string stderr = await killer.StandardError.ReadToEndAsync();
        await killer.WaitForExitAsync();
        if (!ignoreFailure)
        {
            Assert.True(killer.ExitCode == 0, $"kill -TERM {processId} exited with {killer.ExitCode}: {stderr}");
        }
    }

    internal static async Task WriteFrameAsync(Stream stream, CommandRequest request)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, DaemonSerializationContext.Default.CommandRequest);
        await stream.WriteAsync(BitConverter.GetBytes(json.Length));
        await stream.WriteAsync(json);
        await stream.FlushAsync();
    }

    internal sealed class DaemonProcess : IAsyncDisposable
    {
        private readonly DirectoryInfo _root;
        private readonly StringBuilder _stdoutBuffer;
        private readonly StringBuilder _stderrBuffer;
        private readonly object _outputLock;
        private readonly Task _stdoutTask;
        private readonly Task _stderrTask;

        public Process Process { get; }
        public string ConfigDir { get; }
        public string SocketPath { get; }

        public string Logs
        {
            get
            {
                lock (_outputLock)
                {
                    return $"STDOUT:\n{_stdoutBuffer}\nSTDERR:\n{_stderrBuffer}";
                }
            }
        }

        private DaemonProcess(
            DirectoryInfo root,
            Process process,
            string configDir,
            string socketPath,
            StringBuilder stdoutBuffer,
            StringBuilder stderrBuffer,
            object outputLock,
            Task stdoutTask,
            Task stderrTask)
        {
            _root = root;
            Process = process;
            ConfigDir = configDir;
            SocketPath = socketPath;
            _stdoutBuffer = stdoutBuffer;
            _stderrBuffer = stderrBuffer;
            _outputLock = outputLock;
            _stdoutTask = stdoutTask;
            _stderrTask = stderrTask;
        }

        public static Task<DaemonProcess> StartAsync(Action<string>? seedConfig = null)
        {
            DirectoryInfo root = Directory.CreateTempSubdirectory("xb-d-");
            string appDir = Path.Combine(root.FullName, "app");
            string runDir = Path.Combine(root.FullName, "run");
            string cacheDir = Path.Combine(root.FullName, "cache");
            string homeDir = Path.Combine(root.FullName, "home");
            string configDir = Path.Combine(appDir, "Config");
            string socketPath = Path.Combine(runDir, "daemon.sock");

            CopyDirectory(AppContext.BaseDirectory, appDir, skipDirName: "Config");
            Directory.CreateDirectory(runDir);
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(homeDir);
            Directory.CreateDirectory(configDir);
            seedConfig?.Invoke(configDir);

            var launch = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { Path.Combine(appDir, "XboxPrefill.dll") },
                WorkingDirectory = runDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            launch.Environment["PREFILL_SOCKET_PATH"] = socketPath;
            launch.Environment["PREFILL_RESPONSES_DIR"] = runDir;
            launch.Environment["XDG_CACHE_HOME"] = cacheDir;
            launch.Environment["HOME"] = homeDir;
            launch.Environment.Remove("PREFILL_TCP_PORT");
            launch.Environment.Remove("PREFILL_SOCKET_SECRET");
            launch.Environment.Remove("PREFILL_MAX_LIFETIME_SECONDS");

            Process process = Process.Start(launch)
                ?? throw new InvalidOperationException("Could not start XboxPrefill daemon process.");

            var stdoutBuffer = new StringBuilder();
            var stderrBuffer = new StringBuilder();
            var outputLock = new object();
            Task stdoutTask = PumpAsync(process.StandardOutput, stdoutBuffer, outputLock);
            Task stderrTask = PumpAsync(process.StandardError, stderrBuffer, outputLock);

            return Task.FromResult(new DaemonProcess(
                root,
                process,
                configDir,
                socketPath,
                stdoutBuffer,
                stderrBuffer,
                outputLock,
                stdoutTask,
                stderrTask));
        }

        public async Task WaitUntilListeningAsync()
        {
            DateTime limit = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < limit)
            {
                if (Process.HasExited)
                {
                    await Task.WhenAll(_stdoutTask, _stderrTask);
                    throw new InvalidOperationException($"Daemon exited early with code {Process.ExitCode}.\n{Logs}");
                }

                if (File.Exists(SocketPath))
                {
                    try
                    {
                        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                        await probe.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath));
                        return;
                    }
                    catch (SocketException)
                    {
                    }
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"Daemon did not listen on {SocketPath} within 15 seconds.\n{Logs}");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                    using var killLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await Process.WaitForExitAsync(killLimit.Token);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                Process.Dispose();
                try
                {
                    await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception)
                {
                }
                try
                {
                    if (new DirectoryInfo(ConfigDir).LinkTarget is not null)
                    {
                        File.Delete(ConfigDir);
                    }
                    if (_root.Exists)
                    {
                        _root.Delete(recursive: true);
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        private static async Task PumpAsync(StreamReader reader, StringBuilder target, object gate)
        {
            char[] buffer = new char[1024];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
            {
                lock (gate)
                {
                    target.Append(buffer, 0, read);
                }
            }
        }

        private static void CopyDirectory(string sourceDir, string destDir, string? skipDirName = null)
        {
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destDir, Path.GetFileName(file));
                File.Copy(file, destFile, overwrite: true);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string name = Path.GetFileName(subDir);
                if (skipDirName != null && string.Equals(name, skipDirName, StringComparison.Ordinal))
                {
                    continue;
                }
                CopyDirectory(subDir, Path.Combine(destDir, name));
            }
        }
    }
}

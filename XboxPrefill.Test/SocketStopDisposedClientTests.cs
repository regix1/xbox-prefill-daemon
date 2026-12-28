using System.Net;
using System.Net.Sockets;
using XboxPrefill.Api;

namespace XboxPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class SocketStopDisposedClientTests
{
    private const string SocketSecretVariable = "PREFILL_SOCKET_SECRET";

    [Fact]
    public async Task StopAsyncSucceedsAfterBroadcastClosesClientSocketAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        string? originalSecret = Environment.GetEnvironmentVariable(SocketSecretVariable);
        Environment.SetEnvironmentVariable(SocketSecretVariable, null);
        var progress = new ClientErrorProgress();
        int port = CacheStatusTests.GetUnusedTcpPort();
        await using var server = new SocketServer(port, progress, IPAddress.Loopback);
        try
        {
            await server.StartAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await progress.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Place unread bytes in the client buffer so closing with linger zero sends TCP RST.
            await server.BroadcastProgressAsync(new ProgressEvent(new PrefillProgressUpdate()));
            Assert.True(client.Client.Poll(5_000_000, SelectMode.SelectRead), "Client never received the initial event.");
            client.LingerState = new LingerOption(true, 0);
            client.Client.Close();
            try
            {
                await progress.ClientErrorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"Client error handler did not run. Logs: {progress.DumpLogs()}", ex);
            }

            var largeEvent = new ProgressEvent(new PrefillProgressUpdate { Message = new string('x', 65536) });
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!progress.SendFailed.Task.IsCompleted && DateTime.UtcNow < deadline)
            {
                await server.BroadcastProgressAsync(largeEvent);
            }
            Assert.True(progress.SendFailed.Task.IsCompleted, "Broadcasting to the reset client never failed.");

            Exception? stopError = await Record.ExceptionAsync(() => server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(stopError is null, $"StopAsync threw {stopError?.GetType().Name}: {stopError?.Message}");
        }
        finally
        {
            progress.ReleaseClientError();
            Environment.SetEnvironmentVariable(SocketSecretVariable, originalSecret);
        }
    }

    // Re-declares IPrefillProgress because NullProgress.OnLog is not virtual.
    private sealed class ClientErrorProgress : NullProgress, IPrefillProgress
    {
        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ClientErrorEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SendFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _logs = new();
        private readonly TaskCompletionSource _releaseClientError = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseClientError() => _releaseClientError.TrySetResult();

        public string DumpLogs() => string.Join(" | ", _logs);

        public new void OnLog(LogLevel level, string message)
        {
            _logs.Enqueue($"[{level}] {message}");
            if (message.StartsWith("Client connected:", StringComparison.Ordinal))
            {
                Connected.TrySetResult();
            }
            else if (message.StartsWith("Failed to send event to ", StringComparison.Ordinal))
            {
                SendFailed.TrySetResult();
            }
            else if (message.StartsWith("Client ", StringComparison.Ordinal) && message.Contains(" error:", StringComparison.Ordinal))
            {
                ClientErrorEntered.TrySetResult();
                _releaseClientError.Task.Wait(TimeSpan.FromSeconds(10));
            }
        }
    }
}

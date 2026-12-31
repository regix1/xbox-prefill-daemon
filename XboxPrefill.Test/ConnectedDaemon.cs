using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;

namespace XboxPrefill.Test;

/// <summary>
/// A started daemon with one connected client, which sends its commands over the socket as the manager does. So they go
/// through the command lanes, and a wait in one command holds back every command that waits behind it. Its sign-ins ask
/// the given Microsoft and Xbox from the moment they renew a login.
/// </summary>
internal sealed class ConnectedDaemon : IAsyncDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly string? _originalSecret;
    private readonly int _port;
    private readonly HttpMessageHandler _microsoft;
    private readonly TcpClient _client = new();
    private readonly TcpClient _otherClient = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _answers = new();
    private readonly ConcurrentQueue<JsonElement> _events = new();
    private int _sent;

    private ConnectedDaemon(SocketCommandInterface commands, int port, HttpMessageHandler microsoft, string? originalSecret)
    {
        Commands = commands;
        _port = port;
        _microsoft = microsoft;
        _originalSecret = originalSecret;
        SelectedAppsEstimateTests.SetField(PrivateField(commands, "_progress"), "_logSink", new DaemonLogSink(WriteLog));
    }

    public SocketCommandInterface Commands { get; }

    /// <summary>Every line of the daemon's log.</summary>
    public ConcurrentQueue<string> Log { get; } = new();

    /// <summary>The state of every sign-in message that arrived, in their order.</summary>
    public string?[] States => AuthStates.Select(state => state.GetProperty("state").GetString()).ToArray();

    /// <summary>True once the daemon asked for a sign-in code.</summary>
    public bool AskedForACode => _events.Any(message => message.GetProperty("type").GetString() == "credential-challenge");

    private IEnumerable<JsonElement> AuthStates => _events
        .Where(message => message.GetProperty("type").GetString() == "auth-state")
        .Select(message => message.GetProperty("data"));

    public static async Task<ConnectedDaemon> StartAsync(HttpMessageHandler microsoft, Func<int, SocketCommandInterface> create)
    {
        // The daemon reads it when it is created, and a client would have to send it first.
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        int port = CacheStatusTests.GetUnusedTcpPort();
        var daemon = new ConnectedDaemon(create(port), port, microsoft, originalSecret);
        await daemon.Commands.StartAsync();
        await daemon.ConnectAsync(daemon._client);
        _ = daemon.ReadAsync();
        return daemon;
    }

    /// <summary>A daemon that is signed in with this account, whose runs do what is given.</summary>
    public static SocketCommandInterface SignedIn(
        int port, XboxAccountManager account, HttpMessageHandler xbox, Func<PrefillRun, CancellationToken, Task> execute, TimeProvider? clock = null)
    {
#pragma warning disable CA2000 // The session disposes its clients, and they dispose these handlers.
        var clients = new HttpClientFactory(AnsiConsole.Console, account,
            new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, _ => null), new ApiAuthAndTimeoutTests.CatalogOverrideHandler(xbox, _ => null));
#pragma warning restore CA2000
        var commands = new SocketCommandInterface(port, new PrefillProtocol(3, "3"), execute, clock);
        SelectedAppsEstimateTests.SetField(commands, "_api", ApiAuthAndTimeoutTests.CreateApi(clients, ["OWNED"]));
        return commands;
    }

    public Task<JsonElement> SendAsync(string type) => SendAsync(new CommandRequest { Type = type });

    /// <summary>Sends a command under an id of its own and returns its answer.</summary>
    public async Task<JsonElement> SendAsync(CommandRequest request)
    {
        request.Id = $"{request.Type}-{Interlocked.Increment(ref _sent)}";
        TaskCompletionSource<JsonElement> answer = _answers.GetOrAdd(request.Id, _ => NewAnswer());
        await _writing.WaitAsync();
        try { await CacheStatusTests.WriteCommandAsync(_client.GetStream(), request); }
        finally { _writing.Release(); }
        return await answer.Task;
    }

    /// <summary>The command that signs in: login, or the one that brings a login of the manager.</summary>
    public static CommandRequest SignInRequest(string command, string refreshToken) => command == "login"
        ? new CommandRequest { Id = "sign-in", Type = command }
        : DaemonCommandTests.EncryptedAutoLogin(refreshToken);

    /// <summary>Starts a run and returns once it works.</summary>
    public async Task StartRunAsync(string id)
    {
        CommandResponse started = await Commands.HandleCommandAsync(
            ConcurrentPrefillTests.Start(id, (PrefillProtocol)PrivateField(Commands, "_protocol")), CancellationToken.None);
        Assert.True(started.Success, started.Error);
    }

    /// <summary>The state of a run, or null once it has ended.</summary>
    public string? RunState(string id)
        => ((OwnedOperationCoordinator)PrivateField(Commands, "_prefillOperation")).GetActiveOperations()
            .FirstOrDefault(run => run.OperationId == id)?.State;

    public async Task<JsonElement> StatusAsync()
        => (await SendAsync("status").WaitAsync(Limit)).GetProperty("data");

    /// <summary>Asks for the status until it fits, and returns that answer.</summary>
    public async Task<JsonElement> WaitForStatusAsync(Func<JsonElement, bool> fits, TimeSpan limit)
    {
        DateTime end = DateTime.UtcNow + limit;
        while (true)
        {
            JsonElement status = await StatusAsync();
            if (fits(status)) { return status; }
            Assert.True(DateTime.UtcNow < end, $"the status stayed {status.GetRawText()}");
            await Task.Delay(10);
        }
    }

    /// <summary>Waits for the first sign-in message with this state.</summary>
    public async Task<JsonElement> WaitForStateAsync(string state)
    {
        await ConcurrentPrefillTests.WaitUntilAsync(() => States.Contains(state));
        return AuthStates.First(message => message.GetProperty("state").GetString() == state);
    }

    /// <summary>
    /// Connects a second client and holds what is sent to it, so a message to every client is still going out until the
    /// lock is released. That has to be within 4 seconds, or the daemon closes the client.
    /// </summary>
    public async Task<SemaphoreSlim> HoldMessagesAsync()
    {
        IDictionary clients = Clients;
        object[] before = clients.Values.Cast<object>().ToArray();
        await ConnectAsync(_otherClient);
        object other = clients.Values.Cast<object>().Except(before).Single();
        var sendLock = (SemaphoreSlim)other.GetType().GetProperty("SendLock")!.GetValue(other)!;
        await sendLock.WaitAsync();
        return sendLock;
    }

    /// <summary>The client goes away, as a manager that ends or loses its connection does.</summary>
    public void Disconnect() => _client.Close();

    public static bool Flag(JsonElement answer, string name) => answer.TryGetProperty(name, out JsonElement value) && value.GetBoolean();

    /// <summary>The text of a field, or null when the answer leaves it out.</summary>
    public static string? Text(JsonElement answer, string name) => answer.TryGetProperty(name, out JsonElement value) ? value.GetString() : null;

    public static void AssertSuccess(JsonElement answer) => Assert.True(Flag(answer, "success"), answer.GetRawText());

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Commands.StopAsync();
            await Commands.DisposeAsync();
        }
        finally
        {
            _client.Dispose();
            _otherClient.Dispose();
            _writing.Dispose();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", _originalSecret);
        }
    }

    private IDictionary Clients => (IDictionary)PrivateField(PrivateField(Commands, "_socketServer"), "_clients");

    private static object PrivateField(object target, string name) => SavedLoginOutlivesRefusedReadsTests.PrivateField(target, name);

    private static TaskCompletionSource<JsonElement> NewAnswer() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The daemon writes this line after it built the account manager and before the first request, in the thread that
    // signs in. So no sign-in of a saved or handed over login uses the network.
    private void WriteLog(string line)
    {
        Log.Enqueue(line);
        if (!line.Contains("Refreshing Xbox access token", StringComparison.Ordinal)) { return; }

        object manager = PrivateField(PrivateField(Commands, "_api"), "_xboxManager");
        SelectedAppsEstimateTests.SetField(PrivateField(manager, "_accountManager"), "_client", new HttpClient(_microsoft, disposeHandler: false));
        SelectedAppsEstimateTests.SetField(PrivateField(manager, "_httpClientFactory"), "_sharedClient", new HttpClient(_microsoft, disposeHandler: false));
    }

    private async Task ConnectAsync(TcpClient client)
    {
        int before = Clients.Count;
        await client.ConnectAsync(IPAddress.Loopback, _port);
        await ConcurrentPrefillTests.WaitUntilAsync(() => Clients.Count == before + 1);
    }

    private async Task ReadAsync()
    {
        try
        {
            while (true)
            {
                using JsonDocument frame = await CacheStatusTests.ReadFrameAsync(_client.GetStream());
                JsonElement message = frame.RootElement.Clone();
                // Only events carry a type.
                if (message.TryGetProperty("type", out _)) { _events.Enqueue(message); }
                else { _answers.GetOrAdd(message.GetProperty("id").GetString()!, _ => NewAnswer()).TrySetResult(message); }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The connection has ended.
        }
    }
}

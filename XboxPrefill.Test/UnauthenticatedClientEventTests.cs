using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using XboxPrefill.Api;

namespace XboxPrefill.Test;

/// <summary>
/// With a socket secret set, a process that connects but never sends the secret must not receive pushed
/// events. The sign-in event carries the device code in clear text.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class UnauthenticatedClientEventTests
{
    private const string SocketSecretVariable = "PREFILL_SOCKET_SECRET";
    private const string Secret = "manager-secret";

    [Fact]
    public async Task ClientWithoutTheSecretNeverReceivesTheSignInCode()
    {
        var originalSecret = Environment.GetEnvironmentVariable(SocketSecretVariable);
        Environment.SetEnvironmentVariable(SocketSecretVariable, Secret);
        var port = GetUnusedTcpPort();
        await using var server = new SocketServer(port, bindAddress: IPAddress.Loopback)
        {
            OnCommand = (request, _) => Task.FromResult(new CommandResponse { Id = request.Id, Success = true })
        };

        try
        {
            await server.StartAsync();
            var clients = (System.Collections.IDictionary)typeof(SocketServer)
                .GetField("_clients", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;

            using var bystander = new TcpClient();
            await bystander.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);

            using var manager = new TcpClient();
            await manager.ConnectAsync(IPAddress.Loopback, port);
            var managerStream = manager.GetStream();
            await WriteCommandAsync(managerStream, new CommandRequest
            {
                Id = "auth-id",
                Type = "auth",
                Parameters = new Dictionary<string, string> { ["secret"] = Secret }
            });
            using (var authReply = await ReadFrameAsync(managerStream).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.True(authReply.RootElement.GetProperty("success").GetBoolean());
            }

            await server.BroadcastCredentialChallengeAsync(new CredentialChallengeEvent(
                SecureCredentialExchange.CreateChallenge("device-code", "https://www.microsoft.com/link", "SIGNCODE")));
            using (var managerEvent = await ReadFrameAsync(managerStream).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal("credential-challenge", managerEvent.RootElement.GetProperty("type").GetString());
            }

            // The bystander now sends a command without the secret. Its first frame must be the refusal of that
            // command; a sign-in event ahead of it means the code was pushed to a client that never authenticated.
            var bystanderStream = bystander.GetStream();
            await WriteCommandAsync(bystanderStream, new CommandRequest { Id = "status-id", Type = "status" });
            using var first = await ReadFrameAsync(bystanderStream).WaitAsync(TimeSpan.FromSeconds(5));
            var firstType = first.RootElement.TryGetProperty("type", out var type) ? type.GetString() : null;
            Assert.True(firstType != "credential-challenge",
                "A client that never sent the socket secret received the sign-in event: " + first.RootElement.GetRawText());
            Assert.Equal("status-id", first.RootElement.GetProperty("id").GetString());
            Assert.False(first.RootElement.GetProperty("success").GetBoolean());
        }
        finally
        {
            await server.StopAsync();
            Environment.SetEnvironmentVariable(SocketSecretVariable, originalSecret);
        }
    }

    private static async Task WriteCommandAsync(NetworkStream stream, CommandRequest request)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, DaemonSerializationContext.Default.CommandRequest));
        await stream.WriteAsync(BitConverter.GetBytes(bytes.Length));
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static async Task<JsonDocument> ReadFrameAsync(NetworkStream stream)
    {
        var length = new byte[4];
        await stream.ReadExactlyAsync(length);
        var body = new byte[BitConverter.ToInt32(length, 0)];
        await stream.ReadExactlyAsync(body);
        return JsonDocument.Parse(body);
    }

    private static int GetUnusedTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}

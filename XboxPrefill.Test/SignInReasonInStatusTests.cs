using System.Text.Json;
using XboxPrefill.Api;

namespace XboxPrefill.Test;

/// <summary>
/// A sign-in that cannot read the saved login names that reason in the state the daemon pushes. A manager whose
/// connection dropped before that push reads the status, and needs the same reason there.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class SignInReasonInStatusTests : IDisposable
{
    private const string Reason = "login-file-unreadable";

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task TheStatusAnswerNamesTheUnreadableLoginFileAsync(string command)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        await using var commands = new SocketCommandInterface(CacheStatusTests.GetUnusedTcpPort());

        JsonElement failed;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            CommandResponse started = await commands.HandleCommandAsync(
                command == "login" ? new CommandRequest { Id = "sign-in", Type = command } : DaemonCommandTests.EncryptedAutoLogin(),
                CancellationToken.None);
            Assert.True(started.Success, started.Error);
            DateTime limit = DateTime.UtcNow.AddSeconds(10);
            while ((failed = await ReadStatusAsync(commands)).GetProperty("isLoggingIn").GetBoolean())
            {
                Assert.True(DateTime.UtcNow < limit, "the sign-in did not end");
                await Task.Delay(10);
            }
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        Assert.False(failed.GetProperty("isLoggedIn").GetBoolean());
        Assert.True(
            failed.EnumerateObject().Any(field => field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() == Reason),
            $"the sign-in could not read the saved login, and the status answer does not say so: {failed.GetRawText()}");
        // The manager reads a pushed reason under this name and ends the sign-in that runs at that moment.
        Assert.False(failed.TryGetProperty("reasonCode", out _), failed.GetRawText());
    }

    /// <summary>The data of the status answer as a manager reads it.</summary>
    private static async Task<JsonElement> ReadStatusAsync(SocketCommandInterface commands)
    {
        CommandResponse answer = await commands.HandleCommandAsync(
            new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None);
        using JsonDocument text = JsonDocument.Parse(
            JsonSerializer.Serialize(answer, DaemonSerializationContext.Default.CommandResponse));
        return text.RootElement.GetProperty("data").Clone();
    }
}

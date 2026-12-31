using System.Text.Json;
using XboxPrefill.Api;

namespace XboxPrefill.Test;

/// <summary>
/// A sign-in that cannot read the saved login names that reason in the state the daemon pushes. A manager whose
/// connection dropped before that push reads the status, and needs the same reason and the same text there.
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

    // A client that missed the push reads the same text in the status, from the first answer that says no sign-in runs.
    [Theory]
    [InlineData("login", "cancel-login")]
    [InlineData("login", "logout")]
    [InlineData("provide-auto-login", "cancel-login")]
    [InlineData("provide-auto-login", "logout")]
    public async Task TheStatusAnswerHasTheTextOfTheFailedSignInUntilTheNextStepAsync(string command, string next)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var xbox = new SharedLoginFolderTests.XboxAccounts();
        xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        CommandRequest signIn = ConnectedDaemon.SignInRequest(command, "a.b.c");
        await using ConnectedDaemon daemon = await ConnectedDaemon.StartAsync(xbox, port => new SocketCommandInterface(port));
        JsonElement failed;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync(signIn).WaitAsync(ConnectedDaemon.Limit));
            failed = await daemon.WaitForStatusAsync(status => !ConnectedDaemon.Flag(status, "isLoggingIn"), ConnectedDaemon.Limit);
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }
        JsonElement pushed = await daemon.WaitForStateAsync("awaiting-login");
        string? text = ConnectedDaemon.Text(pushed, "message");
        Assert.NotNull(text);
        Assert.Equal(text, ConnectedDaemon.Text(failed, "signInFailureMessage"));
        Assert.DoesNotContain("a.b.c", text, StringComparison.Ordinal);

        if (next == "logout")
        {
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync("logout").WaitAsync(ConnectedDaemon.Limit));
        }
        else
        {
            TaskCompletionSource answer = xbox.HoldNext();
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync("login").WaitAsync(ConnectedDaemon.Limit));
            Assert.Null(ConnectedDaemon.Text(await daemon.StatusAsync(), "signInFailureMessage"));
            await ConcurrentPrefillTests.WaitUntilAsync(() => xbox.Sent.Count == 1);
            var signInEnd = (CancellationTokenSource)SavedLoginOutlivesRefusedReadsTests.PrivateField(daemon.Commands, "_loginCts");
            Task<JsonElement> canceled = daemon.SendAsync("cancel-login");
            await ConcurrentPrefillTests.WaitUntilAsync(() => signInEnd.IsCancellationRequested);
            answer.SetResult();
            ConnectedDaemon.AssertSuccess(await canceled.WaitAsync(ConnectedDaemon.Limit));
        }

        JsonElement after = await daemon.StatusAsync();
        Assert.False(ConnectedDaemon.Flag(after, "isLoggedIn"), after.GetRawText());
        Assert.Null(ConnectedDaemon.Text(after, "signInFailureMessage"));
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

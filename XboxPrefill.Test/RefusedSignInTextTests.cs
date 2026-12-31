using System.Text.Json;
using XboxPrefill.Api;

namespace XboxPrefill.Test;

/// <summary>
/// Microsoft refuses a sign-in, and the message about it does not arrive. The status says the same as that message, for as
/// long as the refused sign-in is the last one.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class RefusedSignInTextTests : IDisposable
{
    private const string Field = "signInFailureMessage";
    // A login of the manager that Microsoft does not know.
    private const string Unknown = "u.9.1";

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();

    public void Dispose()
    {
        SharedLoginFolderTests.OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // The daemon ends the sign-in and stores its text in several steps, so the first answer after the end counts.
    [Fact]
    public async Task TheFirstStatusAfterEveryRefusalHasTheTextOfTheMessageAsync()
    {
        await using ConnectedDaemon daemon = await StartAsync();
        var texts = new List<string?>();
        for (int attempt = 0; attempt < 20; attempt++)
        {
            JsonElement status = await FailAsync(daemon, "provide-auto-login");
            texts.Add(ConnectedDaemon.Text(status, Field));
        }

        string? pushed = ConnectedDaemon.Text(await daemon.WaitForStateAsync("awaiting-login"), "message");
        Assert.False(string.IsNullOrEmpty(pushed));
        Assert.All(texts, text => Assert.Equal(pushed, text));
    }

    // Nobody is connected when Microsoft refuses, so nobody gets the message.
    [Fact]
    public async Task ARefusalNobodyHeardOfIsInTheStatusAsync()
    {
        string? pushed;
        await using (ConnectedDaemon heard = await StartAsync())
        {
            await FailAsync(heard, "provide-auto-login");
            pushed = ConnectedDaemon.Text(await heard.WaitForStateAsync("awaiting-login"), "message");
        }

        await using ConnectedDaemon daemon = await StartAsync();
        daemon.Disconnect();
        CommandResponse started = await daemon.Commands.HandleCommandAsync(
            ConnectedDaemon.SignInRequest("provide-auto-login", Unknown), CancellationToken.None);
        Assert.True(started.Success, started.Error);
        StatusData status = await ReadStatusAsync(daemon);
        DateTime limit = DateTime.UtcNow + ConnectedDaemon.Limit;
        while (status.IsLoggingIn)
        {
            Assert.True(DateTime.UtcNow < limit, "the sign-in did not end");
            await Task.Delay(10);
            status = await ReadStatusAsync(daemon);
        }

        Assert.False(string.IsNullOrEmpty(pushed));
        using JsonDocument answer = JsonDocument.Parse(JsonSerializer.Serialize(status, DaemonSerializationContext.Default.StatusData));
        Assert.Equal(pushed, ConnectedDaemon.Text(answer.RootElement, Field));
    }

    [Theory]
    [InlineData("provide-auto-login")]
    [InlineData("login")]
    public async Task TheTextNamesNoLoginAsync(string command)
    {
        if (OperatingSystem.IsWindows()) { return; }

        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        await using ConnectedDaemon daemon = await StartAsync();
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        JsonElement status = await FailAsync(daemon, command);
        SavedLoginOutlivesRefusedReadsTests.OpenFolder();

        Assert.False(string.IsNullOrEmpty(ConnectedDaemon.Text(status, Field)), $"the status does not say why the sign-in ended: {status.GetRawText()}");
        Assert.All(["o.1.1", "name-of-o", Unknown], secret => Assert.DoesNotContain(secret, status.GetRawText(), StringComparison.Ordinal));
    }

    // The next sign-in waits for Microsoft. The text is gone from its start and does not come back, however it ends.
    [Theory]
    [InlineData("cancel-login")]
    [InlineData("logout")]
    [InlineData("accepted")]
    public async Task TheTextIsGoneOnceTheNextSignInStartsAsync(string ending)
    {
        await using ConnectedDaemon daemon = await StartAsync();
        JsonElement failed = await FailAsync(daemon, "provide-auto-login");
        Assert.False(string.IsNullOrEmpty(ConnectedDaemon.Text(failed, Field)), $"the status does not say why the sign-in ended: {failed.GetRawText()}");

        TaskCompletionSource answer = _xbox.HoldNext();
        CommandRequest accepted = ConnectedDaemon.SignInRequest("provide-auto-login", _xbox.Handover("n"));
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync(accepted).WaitAsync(ConnectedDaemon.Limit));
        JsonElement next = await daemon.StatusAsync();
        Assert.True(ConnectedDaemon.Flag(next, "isLoggingIn"), next.GetRawText());
        Assert.Null(ConnectedDaemon.Text(next, Field));

        if (ending == "accepted") { answer.SetResult(); }
        else { ConnectedDaemon.AssertSuccess(await daemon.SendAsync(ending).WaitAsync(ConnectedDaemon.Limit)); }

        JsonElement ended = await daemon.WaitForStatusAsync(status => !ConnectedDaemon.Flag(status, "isLoggingIn"), ConnectedDaemon.Limit);
        Assert.Equal(ending == "accepted", ConnectedDaemon.Flag(ended, "isLoggedIn"));
        Assert.Null(ConnectedDaemon.Text(ended, Field));
    }

    [Fact]
    public async Task TheTextIsGoneAfterALogOutAsync()
    {
        await using ConnectedDaemon daemon = await StartAsync();
        JsonElement failed = await FailAsync(daemon, "provide-auto-login");
        Assert.False(string.IsNullOrEmpty(ConnectedDaemon.Text(failed, Field)), $"the status does not say why the sign-in ended: {failed.GetRawText()}");

        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("logout").WaitAsync(ConnectedDaemon.Limit));

        Assert.Null(ConnectedDaemon.Text(await daemon.StatusAsync(), Field));
    }

    private Task<ConnectedDaemon> StartAsync() => ConnectedDaemon.StartAsync(_xbox, port => new SocketCommandInterface(port));

    private static async Task<StatusData> ReadStatusAsync(ConnectedDaemon daemon)
        => Assert.IsType<StatusData>((await daemon.Commands.HandleCommandAsync(
            new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None)).Data);

    // Returns the first status that says no sign-in runs.
    private static async Task<JsonElement> FailAsync(ConnectedDaemon daemon, string command)
    {
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync(ConnectedDaemon.SignInRequest(command, Unknown)).WaitAsync(ConnectedDaemon.Limit));
        JsonElement status = await daemon.WaitForStatusAsync(answer => !ConnectedDaemon.Flag(answer, "isLoggingIn"), ConnectedDaemon.Limit);
        Assert.False(ConnectedDaemon.Flag(status, "isLoggedIn"), status.GetRawText());
        return status;
    }
}

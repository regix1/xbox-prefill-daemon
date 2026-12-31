using System.Net;
using System.Reflection;
using System.Text.Json;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;
using XboxPrefill.Models.Exceptions;

namespace XboxPrefill.Test;

/// <summary>
/// Xbox Live refuses an access token that the daemon has already replaced, because it renewed its login meanwhile or
/// because another container with the same login folder signed in. That refusal says nothing about the login that counts
/// now.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class LateRefusalTests : IDisposable
{
    private readonly SharedLoginFolderTests.Container _outside = SharedLoginFolderTests.Container.Capture();
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly SharedLoginFolderTests.Container _other = new();

    public void Dispose()
    {
        _outside.Enter();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // Xbox Live refuses the token of the library, or the one of the packages with either of its two answers.
    [Theory]
    [InlineData("get-owned-games", HttpStatusCode.Unauthorized)]
    [InlineData("get-cdn-info", HttpStatusCode.Unauthorized)]
    [InlineData("get-cdn-info", HttpStatusCode.Forbidden)]
    public async Task ARefusalOfRenewedTokensKeepsTheDaemonSignedInAsync(string command, HttpStatusCode refusal)
    {
        XboxAccountManager account = SignedInAccount();
        await using ConnectedDaemon daemon = await StartAsync(account);
        await daemon.StartRunAsync("works");
        _xbox.RefusedAccess = Access(command, "o.1.1");
        _xbox.RefusedStatus = refusal;
        Task<JsonElement> read = daemon.SendAsync(Read(command));
        await _xbox.RefusedRead.Task.WaitAsync(ConnectedDaemon.Limit);

        SharedLoginFolderTests.RunOut(account);
        await account.LoginAsync(interactive: false);
        Assert.Equal("o.1.2", account.Account.RefreshToken);
        _xbox.RefuseNow.SetResult();
        JsonElement late = await read.WaitAsync(ConnectedDaemon.Limit);

        Assert.False(ConnectedDaemon.Flag(late, "success"));
        Assert.NotNull(ConnectedDaemon.Text(late, "error"));
        await AssertNothingEndedAsync(daemon, late);
        AssertStoredLoginIsGood("o.1.2");
        string said = late.GetRawText() + string.Join('\n', daemon.Log);
        Assert.DoesNotContain("title-of-", said, StringComparison.Ordinal);
        Assert.DoesNotContain("update-of-", said, StringComparison.Ordinal);

        // A refusal of the token that counts signs out as before, although an earlier one came too late.
        _xbox.RefusedAccess = Access(command, "o.1.2");
        JsonElement lost = await daemon.SendAsync(Read(command)).WaitAsync(ConnectedDaemon.Limit);

        Assert.Equal("auth-lost", ConnectedDaemon.Text(lost, "errorCode"));
        Assert.True(ConnectedDaemon.Flag(lost, "requiresLogin"));
        await daemon.WaitForStateAsync("auth-required");
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("works") == null);
    }

    // Through the socket interface: the account manager alone goes on with the new login also when the daemon signs out.
    [Fact]
    public async Task ARefusalAfterTheOtherContainerSignedInKeepsTheDaemonSignedInAsync()
    {
        XboxAccountManager account = SignedInAccount();
        await using ConnectedDaemon daemon = await StartAsync(account);
        await daemon.StartRunAsync("works");
        await SignInInTheOtherContainerAsync("n");

        _xbox.RefusedAccess = SharedLoginFolderTests.XboxAccounts.TitleAccess("o.1.1");
        _xbox.RefuseNow.SetResult();
        JsonElement late = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);

        await AssertNothingEndedAsync(daemon, late);
        AssertStoredLoginIsGood("n.2.2");
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit));
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader("n.2.2"), _xbox.Reads.Last().Authorization);
    }

    // A run meets the late refusal: that run fails for itself, and nobody is signed out.
    [Fact]
    public async Task ALateRefusalInARunFailsOnlyThatRunAsync()
    {
        XboxAccountManager account = SignedInAccount();
        await using ConnectedDaemon daemon = await ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(port, account, _xbox,
            (run, cancellationToken) => run.OperationId == "refused"
                ? throw new XboxLoginException("refused", SharedLoginFolderTests.XboxAccounts.TitleHeader("o.9.9"))
                : Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)));
        await daemon.StartRunAsync("works");

        await daemon.StartRunAsync("refused");
        await ConcurrentPrefillTests.WaitUntilAsync(() => daemon.RunState("refused") == null);

        JsonElement status = await daemon.StatusAsync();
        Assert.True(ConnectedDaemon.Flag(status, "isLoggedIn"), "the daemon signed out");
        JsonElement ended = Assert.Single(status.GetProperty("recentOperations").EnumerateArray());
        Assert.Equal("failed", ConnectedDaemon.Text(ended, "state"));
        Assert.Equal("download-failed", ConnectedDaemon.Text(ended, "reason"));
        Assert.DoesNotContain("auth-required", daemon.States);
        Assert.NotNull(daemon.RunState("works"));
    }

    [Fact]
    public async Task TheLibraryIsAskedForWithTheAccountOfTheLoginThatWasTakenOverAsync()
    {
        XboxAccountManager account = SignedInAccount();
        await using ConnectedDaemon daemon = await StartAsync(account);
        SharedLoginFolderTests.RunOut(account);
        await SignInInTheOtherContainerAsync("n");
        _xbox.Reads.Clear();

        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit));

        (string path, string authorization) = Assert.Single(_xbox.Reads);
        Assert.Contains("xuid(n)", path, StringComparison.Ordinal);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader("n.2.2"), authorization);
        Assert.Equal("n", ConnectedDaemon.Text(await daemon.StatusAsync(), "accountDisplayName")?["name-of-".Length..]);
    }

    // The login of the other container is taken over while a read of the library waits for the login lock. With the user
    // id of one account and the token of the other, Xbox Live would refuse the token that counts now.
    [Fact]
    public async Task AReadThatWaitsWhileALoginIsTakenOverAsksWithOneAccountAsync()
    {
        XboxAccountManager account = SignedInAccount();
        await SignInInTheOtherContainerAsync("n");
        _xbox.Reads.Clear();
        using var clients = new HttpClientFactory(AnsiConsole.Console, account, _xbox, _xbox);
        var loginLock = (SemaphoreSlim)SavedLoginOutlivesRefusedReadsTests.PrivateField(account, "_loginLock");

        await loginLock.WaitAsync();
        Task<List<TitleHubTitle>> library = new XboxApi(AnsiConsole.Console, clients).GetOwnedTitlesAsync();
        Assert.False(library.IsCompleted, "the read did not wait for the login lock");
        typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(account, SharedLoginFolderTests.SavedAccount());
        loginLock.Release();
        Exception? failure = await Record.ExceptionAsync(() => library.WaitAsync(ConnectedDaemon.Limit));

        (string path, string authorization) = Assert.Single(_xbox.Reads);
        Assert.Contains("xuid(n)", path, StringComparison.Ordinal);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader("n.2.2"), authorization);
        Assert.Null(failure);
    }

    // The login of the other container is taken over while a read waits for the login lock, and it has no access token
    // that is good: Xbox Live refused that one too, or the other container was stopped before it had one. In one case the
    // clock was far ahead when this container renewed its own login, and has been set right since.
    [Theory]
    [InlineData("refused", false, false)]
    [InlineData("stopped", false, false)]
    [InlineData("refused", true, false)]
    [InlineData("refused", false, true)]
    public async Task ALoginTakenOverWithoutAGoodAccessTokenKeepsTheDaemonSignedInAsync(string other, bool renewalRefused, bool clockWasAhead)
    {
        XboxAccountManager account = SignedInAccount();
        if (clockWasAhead)
        {
            SharedLoginFolderTests.RunOut(account);
            _xbox.Lifetime = TimeSpan.FromHours(-8);
            await account.LoginAsync(interactive: false);
            Assert.True(account.TokensAreExpired());
            _xbox.Lifetime = TimeSpan.FromHours(8);
            account.Account.XboxLiveExpiresAt = DateTime.UtcNow + _xbox.Lifetime;
            account.Account.UpdateExpiresAt = DateTime.UtcNow + _xbox.Lifetime;
        }
        await using ConnectedDaemon daemon = await StartAsync(account);
        await daemon.StartRunAsync("works");
        await LeaveNoAccessTokenInTheOtherContainerAsync(other == "stopped");
        var loginLock = (SemaphoreSlim)SavedLoginOutlivesRefusedReadsTests.PrivateField(account, "_loginLock");

        await loginLock.WaitAsync();
        Task<JsonElement> read = daemon.SendAsync("get-owned-games");
        // The read has seen by now that the token of its own login is still good.
        FieldInfo waiting = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ConcurrentPrefillTests.WaitUntilAsync(() => waiting.GetValue(loginLock) != null);
        object?[] noFile = [null];
        Assert.Equal(true, typeof(XboxAccountManager)
            .GetMethod("AdoptStoredLogin", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(account, noFile));
        // An authorization without a token.
        _xbox.RefusedAccess = "";
        _xbox.RefuseNow.SetResult();
        loginLock.Release();
        JsonElement late = await read.WaitAsync(ConnectedDaemon.Limit);

        Assert.False(ConnectedDaemon.Flag(late, "success"));
        await AssertNothingEndedAsync(daemon, late);
        Assert.Contains("Please try again", ConnectedDaemon.Text(late, "error"), StringComparison.Ordinal);

        // The next read renews that login. When Xbox Live refuses its account, the sign-in is lost.
        if (renewalRefused) { _xbox.RefusedAccount = "n"; }
        JsonElement next = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);
        Assert.Equal("n.2.2", _xbox.Sent[^1]);
        if (!renewalRefused)
        {
            ConnectedDaemon.AssertSuccess(next);
            AssertStoredLoginIsGood("n.2.3");
            return;
        }
        Assert.Equal("auth-lost", ConnectedDaemon.Text(next, "errorCode"));
        Assert.True(ConnectedDaemon.Flag(next, "requiresLogin"));
        await daemon.WaitForStateAsync("auth-required");
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
    }

    // Every token looks run out as soon as it is made, as with a clock that is a day ahead. The daemon works while Xbox
    // Live accepts the tokens. A renewal would never end a refused sign-in then, so the refusal itself does.
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ARefusalSignsOutAlthoughTheClockIsFarAheadAsync(HttpStatusCode refusal)
    {
        _xbox.Lifetime = TimeSpan.FromHours(-8);
        _xbox.SaveLogin("o", _xbox.Lifetime);
        await using ConnectedDaemon daemon = await StartAsync(SharedLoginFolderTests.LoadWith(_xbox));
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit));
        Assert.True(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));

        _xbox.RefusedAccess = SharedLoginFolderTests.XboxAccounts.TitleAccess("o.1.3");
        _xbox.RefusedStatus = refusal;
        _xbox.RefuseNow.SetResult();
        JsonElement lost = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);

        Assert.Equal(["o.1.1", "o.1.2"], _xbox.Sent);
        Assert.Equal("auth-lost", ConnectedDaemon.Text(lost, "errorCode"));
        await daemon.WaitForStateAsync("auth-required");
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
    }

    private async Task LeaveNoAccessTokenInTheOtherContainerAsync(bool stopped)
    {
        _other.Enter();
        XboxAccountManager other = SharedLoginFolderTests.LoadWith(_xbox);
        if (stopped)
        {
            using var stop = new CancellationTokenSource();
            _xbox.Answering = stop.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => other.ImportAndLoginAsync(_xbox.Handover("n"), "", stop.Token, stop.Token));
            _xbox.Answering = null;
        }
        else
        {
            await other.ImportAndLoginAsync(_xbox.Handover("n"), "");
            Assert.True(other.ExpireTokens(other.TitleHubAuthorizationHeader));
        }
        _outside.Enter();
        XboxAccount stored = SharedLoginFolderTests.SavedAccount()!;
        Assert.Equal("n.2.2", stored.RefreshToken);
        Assert.Null(stored.XboxLiveToken);
    }

    private static async Task AssertNothingEndedAsync(ConnectedDaemon daemon, JsonElement answer)
    {
        Assert.Null(ConnectedDaemon.Text(answer, "errorCode"));
        Assert.False(ConnectedDaemon.Flag(answer, "requiresLogin"), answer.GetRawText());
        Assert.True(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"), "the daemon signed out");
        Assert.DoesNotContain("auth-required", daemon.States);
        Assert.NotNull(daemon.RunState("works"));
    }

    private static void AssertStoredLoginIsGood(string refreshToken)
    {
        XboxAccount stored = SharedLoginFolderTests.SavedAccount()!;
        Assert.Equal(refreshToken, stored.RefreshToken);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleAccess(refreshToken), stored.XboxLiveToken);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.UpdateAccess(refreshToken), stored.UpdateToken);
    }

    private static string Access(string command, string token) => command == "get-owned-games"
        ? SharedLoginFolderTests.XboxAccounts.TitleAccess(token)
        : SharedLoginFolderTests.XboxAccounts.UpdateAccess(token);

    private static CommandRequest Read(string command) => new() { Type = command, Parameters = new() { ["appIds"] = "[\"OWNED\"]" } };

    private Task<ConnectedDaemon> StartAsync(XboxAccountManager account)
        => ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(port, account, _xbox,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)));

    private XboxAccountManager SignedInAccount()
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        return SharedLoginFolderTests.LoadWith(_xbox);
    }

    private async Task SignInInTheOtherContainerAsync(string name)
    {
        _other.Enter();
        await SharedLoginFolderTests.LoadWith(_xbox).ImportAndLoginAsync(_xbox.Handover(name), "");
        _outside.Enter();
    }
}

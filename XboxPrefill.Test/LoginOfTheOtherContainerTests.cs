using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Settings;

namespace XboxPrefill.Test;

/// <summary>
/// Two containers share one login folder. What a person does in the first one counts in the second one too, whatever the
/// second one was doing with the earlier login at that moment, and two renewals at once cost neither its login.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class LoginOfTheOtherContainerTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    private readonly SharedLoginFolderTests.Container _outside = SharedLoginFolderTests.Container.Capture();
    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();
    private readonly SharedLoginFolderTests.XboxAccounts _xbox = new();
    private readonly SharedLoginFolderTests.Container _first = new();
    private readonly SharedLoginFolderTests.Container _second = new();

    public LoginOfTheOtherContainerTests() => _second.Enter();

    public void Dispose()
    {
        _outside.Enter();
        SharedLoginFolderTests.OpenRefusedFolder();
        _xbox.Dispose();
        _emptyConfig.Dispose();
    }

    // A person signs in in the first container, before or after the second one ends what it does with the earlier login.
    [Theory]
    [InlineData("renewal", true, "n")]
    [InlineData("renewal", true, "o")]
    [InlineData("renewal", false, "n")]
    [InlineData("refused access token", true, "n")]
    [InlineData("refused access token", true, "o")]
    [InlineData("refused access token", false, "n")]
    [InlineData("display name", true, "n")]
    [InlineData("display name", true, "o")]
    [InlineData("display name", false, "n")]
    public async Task ANewSignInStaysAndTheOtherContainerGoesOnWithItAsync(string inTheSecond, bool signInFirst, string signedIn)
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(inTheSecond == "renewal" ? -1 : 8));
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        Func<Task> end;
        switch (inTheSecond)
        {
            case "renewal":
                TaskCompletionSource answer = _xbox.HoldNext();
                Task renewal = account.LoginAsync(interactive: false);
                Assert.Equal(["o.1.1"], _xbox.Sent);
                end = () =>
                {
                    answer.SetResult();
                    return renewal;
                };
                break;
            case "refused access token":
                end = () =>
                {
                    account.ExpireTokens();
                    return Task.CompletedTask;
                };
                break;
            default:
                // A login without a name asks only for the name, and saves it.
                account.Account.DisplayName = null;
                end = () => account.LoginAsync(interactive: false);
                break;
        }

        if (signInFirst) { await SignInInTheFirstContainerAsync(signedIn); }
        await end();
        if (!signInFirst)
        {
            await SignInInTheFirstContainerAsync(signedIn);
            // Until its access tokens run out, the second container has no reason to look.
            SharedLoginFolderTests.RunOut(account);
        }

        string newest = $"{signedIn}.2.2";
        Assert.Equal(newest, SharedLoginFolderTests.SavedRefreshToken());
        await account.LoginAsync(interactive: false);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader(newest), account.TitleHubAuthorizationHeader);
        Assert.Equal("name-of-" + signedIn, account.DisplayName);
        Assert.Equal(newest, SharedLoginFolderTests.SavedRefreshToken());
        _second.Restart();
        Assert.Equal(newest, SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken);
    }

    // Xbox Live refuses the access token the second container still holds. The read was sent before the sign-in, or after
    // it. The next list of games names the account that counts now, and Xbox Live refuses the token of another one there.
    [Theory]
    [InlineData(true, "n")]
    [InlineData(true, "o")]
    [InlineData(false, "n")]
    [InlineData(false, "o")]
    public async Task ARefusedAccessTokenAfterASignInInTheOtherContainerEndsNothingAsync(bool sentBefore, string signedIn)
    {
        XboxAccountManager account = _xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartWithARunAsync(account);
        _xbox.RefusedAccess = SharedLoginFolderTests.XboxAccounts.TitleAccess("o.1.1");
        Task<JsonElement>? read = null;
        if (sentBefore)
        {
            read = daemon.SendAsync("get-owned-games");
            await _xbox.RefusedRead.Task.WaitAsync(ConnectedDaemon.Limit);
        }
        await SignInInTheFirstContainerAsync(signedIn);
        _xbox.RefuseNow.SetResult();
        JsonElement refused = await (read ?? daemon.SendAsync("get-owned-games")).WaitAsync(ConnectedDaemon.Limit);

        await AssertNothingEndedAsync(daemon);
        Assert.NotEqual("auth-lost", ConnectedDaemon.Text(refused, "errorCode"));
        Assert.False(ConnectedDaemon.Flag(refused, "requiresLogin"), refused.GetRawText());
        await AssertTheNextListIsOfAsync(daemon, $"{signedIn}.2.2");
    }

    // The renewal that the list of games needs is held while the other account signs in, or sent afterwards.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheListOfGamesIsReadForTheAccountThatSignedInAsync(bool whileTheRenewalIsHeld)
    {
        XboxAccountManager account = _xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartWithARunAsync(account);
        SharedLoginFolderTests.RunOut(account);
        if (whileTheRenewalIsHeld)
        {
            TaskCompletionSource answer = _xbox.HoldNext();
            Task<JsonElement> read = daemon.SendAsync("get-owned-games");
            await ConcurrentPrefillTests.WaitUntilAsync(() => _xbox.Sent.Count == 1);
            await SignInInTheFirstContainerAsync("n");
            answer.SetResult();
            ConnectedDaemon.AssertSuccess(await read.WaitAsync(ConnectedDaemon.Limit));
        }
        else
        {
            await SignInInTheFirstContainerAsync("n");
        }

        await AssertTheNextListIsOfAsync(daemon, "n.2.2");
        await AssertNothingEndedAsync(daemon);
        Assert.Equal("name-of-n", ConnectedDaemon.Text(await daemon.StatusAsync(), "accountDisplayName"));
    }

    // The renewal is answered after the log out, or before it. The second order passes with the released daemon too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALogOutInTheOtherContainerIsNotUndoneAsync(bool logOutFirst)
    {
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        XboxAccountManager account = _xbox.SignedInAccount();
        ConnectedDaemon daemon = await StartWithARunAsync(account, clock);
        try
        {
            SharedLoginFolderTests.RunOut(account);
            TaskCompletionSource answer = _xbox.HoldNext();
            Task<JsonElement> read = daemon.SendAsync("get-owned-games");
            await ConcurrentPrefillTests.WaitUntilAsync(() => _xbox.Sent.Count == 1);

            if (logOutFirst) { await LogOutInTheFirstContainerAsync(); }
            answer.SetResult();
            await read.WaitAsync(ConnectedDaemon.Limit);
            if (!logOutFirst) { await LogOutInTheFirstContainerAsync(); }

            Assert.False(File.Exists(AccountPath), "the renewal brought the signed-out login back");
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.False(File.Exists(AccountPath), "the save timer brought the signed-out login back");
        }
        finally
        {
            await daemon.DisposeAsync();
        }
        Assert.False(File.Exists(AccountPath), "the stop brought the signed-out login back");
    }

    // Both containers hold the same login, whose access tokens have run out. Microsoft accepts its refresh token once.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoRenewalsAtOnceLeaveBothContainersAGoodLoginAsync(bool firstContainerSendsFirst)
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));
        XboxAccountManager inTheSecond = SharedLoginFolderTests.LoadWith(_xbox);
        _first.Enter();
        XboxAccountManager inTheFirst = SharedLoginFolderTests.LoadWith(_xbox);
        (SharedLoginFolderTests.Container Place, XboxAccountManager Account)[] order =
            firstContainerSendsFirst ? [(_first, inTheFirst), (_second, inTheSecond)] : [(_second, inTheSecond), (_first, inTheFirst)];

        order[0].Place.Enter();
        TaskCompletionSource answer = _xbox.HoldNext();
        Task earlier = order[0].Account.LoginAsync(interactive: false);
        order[1].Place.Enter();
        Task later = order[1].Account.LoginAsync(interactive: false);
        await ConcurrentPrefillTests.WaitUntilAsync(() => later.IsCompleted || _xbox.Sent.Count == 2);
        order[0].Place.Enter();
        answer.SetResult();
        Exception? failureOfTheEarlier = await Record.ExceptionAsync(() => earlier);
        order[1].Place.Enter();
        Exception? failureOfTheLater = await Record.ExceptionAsync(() => later.WaitAsync(ConnectedDaemon.Limit));

        Assert.Null(failureOfTheEarlier);
        Assert.Null(failureOfTheLater);
        Assert.All(order, each =>
        {
            Assert.False(each.Account.TokensAreExpired());
            // The one before it is spent.
            Assert.Equal("o.1.2", each.Account.Account.RefreshToken);
        });
        Assert.Equal("o.1.2", SharedLoginFolderTests.SavedRefreshToken());
    }

    // No renewal takes an hour, so an older file belongs to a killed process. The released daemon named it without the
    // part that tells the processes apart.
    [Fact]
    public async Task ARenewalDeletesTheReservedFilesOfKilledProcessesOnlyAsync()
    {
        string[] left = [$"{AccountPath}.{Guid.NewGuid():N}.4.reserved", $"{AccountPath}.4.reserved"];
        string inUse = $"{AccountPath}.{Guid.NewGuid():N}.1.reserved";
        foreach (string path in left)
        {
            File.WriteAllText(path, "");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-70));
        }
        File.WriteAllText(inUse, "");
        File.SetLastWriteTimeUtc(inUse, DateTime.UtcNow.AddMinutes(-50));
        _xbox.SaveLogin("o", TimeSpan.FromHours(-1));

        await SharedLoginFolderTests.LoadWith(_xbox).LoginAsync(interactive: false);

        Assert.Equal([inUse], Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));
    }

    // The other container renewed the login first. Its new login reaches the file after Microsoft refused this container.
    [Fact]
    public async Task ARefusedRenewalGoesOnWithALoginThatIsSavedAMomentLaterAsync()
    {
        _xbox.SaveLogin("o", TimeSpan.FromHours(8));
        _first.Enter();
        XboxAccountManager other = LoadInTheFirstContainer();
        SharedLoginFolderTests.RunOut(other);
        TaskCompletionSource answer = _xbox.HoldNext();
        Task renewal = other.LoginAsync(interactive: false);
        _second.Enter();
        XboxAccountManager account = SharedLoginFolderTests.LoadWith(_xbox);
        await using ConnectedDaemon daemon = await StartWithARunAsync(account);
        SharedLoginFolderTests.RunOut(account);

        Task<JsonElement> read = daemon.SendAsync("get-owned-games");
        await ConcurrentPrefillTests.WaitUntilAsync(() => read.IsCompleted || _xbox.Sent.Count == 2);
        _first.Enter();
        answer.SetResult();
        await renewal;
        _second.Enter();

        ConnectedDaemon.AssertSuccess(await read.WaitAsync(ConnectedDaemon.Limit));
        await AssertNothingEndedAsync(daemon);
        Assert.Equal(["o.1.1", "o.1.1"], _xbox.Sent);
        await AssertTheNextListIsOfAsync(daemon, "o.1.2");
    }

    // The newer login is in the file before this container sends anything. When its access tokens have run out as well,
    // this container renews that login, and only once.
    [Theory]
    [InlineData(8, new string[0], "n.2.1")]
    [InlineData(-1, new[] { "n.2.1" }, "n.2.2")]
    public async Task ANewerLoginInTheFileIsUsedInsteadOfTheOldTokenAsync(int hoursLeft, string[] sent, string kept)
    {
        XboxAccountManager account = _xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartWithARunAsync(account);
        SharedLoginFolderTests.RunOut(account);
        _xbox.SaveLogin("n", TimeSpan.FromHours(hoursLeft));

        JsonElement read = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);

        Assert.Equal(sent, _xbox.Sent);
        ConnectedDaemon.AssertSuccess(read);
        await AssertNothingEndedAsync(daemon);
        await AssertTheNextListIsOfAsync(daemon, kept);
        _second.Restart();
        Assert.Equal(kept, SharedLoginFolderTests.LoadWith(_xbox).Account?.RefreshToken);
    }

    // Passes with the released daemon too: nobody saved a newer login, so the refusal ends the sign-in.
    [Fact]
    public async Task ARefusedRenewalWithoutANewerLoginSignsOutAsync()
    {
        XboxAccountManager account = _xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartWithARunAsync(account);
        SharedLoginFolderTests.RunOut(account);
        _xbox.Spend("o.1.1");

        JsonElement read = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);

        Assert.Equal("auth-lost", ConnectedDaemon.Text(read, "errorCode"));
        await daemon.WaitForStateAsync("auth-required");
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
    }

    // A signed-in daemon in the second container. Its run "works" goes on until the sign-in is lost.
    private async Task<ConnectedDaemon> StartWithARunAsync(XboxAccountManager account, TimeProvider? clock = null)
    {
        ConnectedDaemon daemon = await ConnectedDaemon.StartAsync(_xbox, port => ConnectedDaemon.SignedIn(port, account, _xbox,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken), clock));
        await daemon.StartRunAsync("works");
        return daemon;
    }

    private static async Task AssertNothingEndedAsync(ConnectedDaemon daemon)
    {
        Assert.True(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"), "the second container signed out");
        Assert.DoesNotContain("auth-required", daemon.States);
        Assert.NotNull(daemon.RunState("works"));
    }

    private async Task AssertTheNextListIsOfAsync(ConnectedDaemon daemon, string login)
    {
        ConnectedDaemon.AssertSuccess(await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit));
        (string path, string authorization) = _xbox.Reads.Last();
        Assert.Contains($"xuid({login.Split('.')[0]})", path, StringComparison.Ordinal);
        Assert.Equal(SharedLoginFolderTests.XboxAccounts.TitleHeader(login), authorization);
        Assert.Equal(login, SharedLoginFolderTests.SavedRefreshToken());
    }

    private async Task SignInInTheFirstContainerAsync(string account)
    {
        _first.Enter();
        await LoadInTheFirstContainer().ImportAndLoginAsync(_xbox.Handover(account), "");
        _second.Enter();
    }

    // This container had a session before, so its next one has another number than the first one of the second container.
    // The released daemon named the reserved file after that number only, and two with the same number refuse each other.
    private XboxAccountManager LoadInTheFirstContainer()
    {
        _ = SharedLoginFolderTests.LoadWith(_xbox);
        return SharedLoginFolderTests.LoadWith(_xbox);
    }

    private async Task LogOutInTheFirstContainerAsync()
    {
        _first.Enter();
        await using var commands = new SocketCommandInterface(0);
        CommandResponse loggedOut = await commands.HandleCommandAsync(new CommandRequest { Id = "logout", Type = "logout" }, CancellationToken.None);
        Assert.True(loggedOut.Success, loggedOut.Error);
        _second.Enter();
    }
}

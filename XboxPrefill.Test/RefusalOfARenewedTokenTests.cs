using System.Net;
using System.Text.Json;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

/// <summary>
/// Xbox Live refuses a request for the access token it was sent with. When the daemon has renewed its tokens since, or is
/// renewing them, only this one request failed: the daemon stays signed in and its other runs go on.
/// </summary>
[Collection("XboxAccountFile")]
public sealed class RefusalOfARenewedTokenTests : IDisposable
{
    // The one game of the library, and the name of the run that prefills it.
    internal const string Game = "OWNED";

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose()
    {
        SharedLoginFolderTests.OpenRefusedFolder();
        _emptyConfig.Dispose();
    }

    // Every access token a command or a run shows Xbox Live counts, as the daemon itself shows them.
    [Theory]
    [InlineData(true, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(false, HttpStatusCode.Forbidden)]
    public async Task ALateRefusalOfAnyRequestEndsOnlyThatRequestAsync(bool renewedBefore, HttpStatusCode refusal)
    {
        var members = new List<(string Command, string Access)>();
        foreach (string command in new[] { "get-owned-games", "get-cdn-info", "get-selected-apps-status", Game })
        {
            using var xbox = new SharedLoginFolderTests.XboxAccounts();
            await using ConnectedDaemon daemon = await StartAsync(xbox.SignedInAccount(), xbox);
            Task<string> ending = EndingAsync(daemon, command);
            // A run goes on to the download after its package request, and there is nothing to download from.
            await ConcurrentPrefillTests.WaitUntilAsync(() => command == Game
                ? AccessTokens(xbox).Contains(SharedLoginFolderTests.XboxAccounts.UpdateAccess("o.1.1"))
                : ending.IsCompleted);
            members.AddRange(AccessTokens(xbox).Distinct().Select(access => (command, access)));
        }
        Assert.Equal(
            [SharedLoginFolderTests.XboxAccounts.TitleAccess("o.1.1"), SharedLoginFolderTests.XboxAccounts.UpdateAccess("o.1.1")],
            members.Select(member => member.Access).Distinct().Order());

        var wrong = new List<string>();
        foreach ((string command, string access) in members)
        {
            wrong.AddRange((await RefuseLateAsync(command, access, refusal, renewedBefore)).Select(fault => $"{command}, {access}: {fault}"));
        }

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // Passes with the released daemon too: the token in use is refused, also after an earlier refusal came too late.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalOfTheTokenInUseSignsOutAsync(bool renewedOnce)
    {
        using var xbox = new SharedLoginFolderTests.XboxAccounts();
        XboxAccountManager account = xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartAsync(account, xbox);
        if (renewedOnce)
        {
            SharedLoginFolderTests.RunOut(account);
            ConnectedDaemon.AssertSuccess(await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit));
        }
        xbox.RefusedAccess = account.Account.XboxLiveToken;
        xbox.RefuseNow.SetResult();

        JsonElement refused = await daemon.SendAsync("get-owned-games").WaitAsync(ConnectedDaemon.Limit);

        Assert.Equal("auth-lost", ConnectedDaemon.Text(refused, "errorCode"));
        Assert.True(ConnectedDaemon.Flag(refused, "requiresLogin"), refused.GetRawText());
        await daemon.WaitForStateAsync("auth-required");
        Assert.False(ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn"));
        // The next sign-in must not use the refused token again.
        Assert.Null(SharedLoginFolderTests.SavedAccount()!.XboxLiveToken);
    }

    // The tokens are renewed before the refusal, or their renewal is only answered after it.
    private static async Task<List<string>> RefuseLateAsync(string command, string access, HttpStatusCode refusal, bool renewedBefore)
    {
        using var xbox = new SharedLoginFolderTests.XboxAccounts { RefusedAccess = access, RefusedStatus = refusal };
        XboxAccountManager account = xbox.SignedInAccount();
        await using ConnectedDaemon daemon = await StartAsync(account, xbox);
        Task<string> ending = EndingAsync(daemon, command);
        await xbox.RefusedRead.Task.WaitAsync(ConnectedDaemon.Limit);

        SharedLoginFolderTests.RunOut(account);
        TaskCompletionSource answer = xbox.HoldNext();
        Task renewal = account.LoginAsync(interactive: false);
        if (renewedBefore)
        {
            answer.SetResult();
            await renewal;
            xbox.RefuseNow.SetResult();
        }
        else
        {
            xbox.RefuseNow.SetResult();
            // The refusal may wait for the renewal, and a status may not.
            await daemon.StatusAsync();
            answer.SetResult();
            await renewal;
        }
        string ended = await ending.WaitAsync(ConnectedDaemon.Limit);

        List<string> wrong = await LossesAsync(daemon, ended);
        if (HoldsAToken(ended)) { wrong.Add("the answer holds an access token"); }
        if (daemon.Log.Any(HoldsAToken)) { wrong.Add("the log holds an access token"); }
        XboxAccount stored = SharedLoginFolderTests.SavedAccount()!;
        if (stored.RefreshToken != "o.1.2" || stored.XboxLiveToken == null || stored.UpdateToken == null)
        {
            wrong.Add($"the file holds {stored.RefreshToken} with the access tokens '{stored.XboxLiveToken}' and '{stored.UpdateToken}'");
        }
        return wrong;
    }

    // What a person lost when a command or a run ended like this.
    internal static async Task<List<string>> LossesAsync(ConnectedDaemon daemon, string ended)
    {
        var losses = new List<string>();
        if (ended.Contains("auth-lost", StringComparison.Ordinal) || ended.Contains("\"requiresLogin\":true", StringComparison.Ordinal))
        {
            losses.Add($"the answer says that the sign-in is lost: {ended}");
        }
        if (!ConnectedDaemon.Flag(await daemon.StatusAsync(), "isLoggedIn")) { losses.Add("the daemon signed out"); }
        if (daemon.States.Contains("auth-required")) { losses.Add("the manager was told to sign in again"); }
        if (daemon.RunState("works") == null) { losses.Add("the other run ended"); }
        return losses;
    }

    private static bool HoldsAToken(string text)
        => text.Contains("title-of-", StringComparison.Ordinal) || text.Contains("update-of-", StringComparison.Ordinal);

    private static IEnumerable<string> AccessTokens(SharedLoginFolderTests.XboxAccounts xbox)
        => xbox.Reads.Select(read => read.Authorization.Split(';')[1]);

    // The run that is named like the game prefills it, and every other run works until it is canceled.
    internal static async Task<ConnectedDaemon> StartAsync(XboxAccountManager account, HttpMessageHandler xbox)
    {
        XboxPrefillApi? api = null;
        ConnectedDaemon daemon = await ConnectedDaemon.StartAsync(xbox, port =>
        {
            SocketCommandInterface commands = ConnectedDaemon.SignedIn(port, account, xbox, (run, cancellationToken) => run.OperationId == Game
                ? api!.PrefillAsync(run, cancellationToken)
                : Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
            api = (XboxPrefillApi)SavedLoginOutlivesRefusedReadsTests.PrivateField(commands, "_api");
            return commands;
        });
        await daemon.StartRunAsync("works");
        return daemon;
    }

    // The answer to a command, or how the run of the game ended.
    internal static async Task<string> EndingAsync(ConnectedDaemon daemon, string command)
    {
        if (command != Game)
        {
            return (await daemon.SendAsync(new CommandRequest
            {
                Type = command,
                Parameters = new() { ["appIds"] = $"[\"{Game}\"]", ["cachedApps"] = $$"""[{"appId":"{{Game}}"}]""" }
            })).GetRawText();
        }

        await daemon.StartRunAsync(Game);
        while (daemon.RunState(Game) != null) { await Task.Delay(10); }
        JsonElement ended = (await daemon.StatusAsync()).GetProperty("recentOperations").EnumerateArray()
            .Single(run => ConnectedDaemon.Text(run, "operationId") == Game);
        return ended.GetRawText();
    }
}

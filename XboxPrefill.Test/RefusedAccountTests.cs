using System.Net;
using LancachePrefill.Common;
using Spectre.Console;
using XboxPrefill.Api;
using XboxPrefill.Handlers;
using XboxPrefill.Models.ApiResponses;

namespace XboxPrefill.Test;

/// <summary>
/// Xbox can refuse the account itself, for example after a ban, while Microsoft still renews its saved sign-in. The
/// daemon must then sign out and let the person sign in with another account.
/// </summary>
public sealed class RefusedAccountTests
{
    [Theory]
    [InlineData("user.auth.xboxlive.com", "get-owned-games")]
    [InlineData("user.auth.xboxlive.com", "get-selected-apps-status")]
    [InlineData("xsts.auth.xboxlive.com", "get-owned-games")]
    [InlineData("xsts.auth.xboxlive.com", "get-selected-apps-status")]
    public async Task AnAccountXboxRefusesIsSignedOutAndTheNextSignInOffersACode(string refusingHost, string command)
    {
        using var logins = new AccountRefreshTests.LoginHandler();
        logins.Release.TrySetResult();
        using var xbox = new RefusedAccountHandler(logins, refusingHost);
        var presented = new LoginCancelTests.PresentRecorder();
        var account = new XboxAccountManager(AnsiConsole.Console, presented, xbox, () => { });
        XboxAccount saved = SelectedAppsEstimateTests.CreateAccountManager().Account;
        saved.XboxLiveExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        saved.UpdateExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        typeof(XboxAccountManager).GetProperty(nameof(XboxAccountManager.Account))!.SetValue(account, saved);
        using var clients = new HttpClientFactory(AnsiConsole.Console, account,
            new CatalogHandler(["OWNED"], 1024), new CatalogHandler(["OWNED"], 1024));
        using XboxPrefillApi api = ApiAuthAndTimeoutTests.CreateApi(clients, ["OWNED"]);
        await using var commands = new SocketCommandInterface(0, new PrefillProtocol(1, "1"), (_, _) => Task.CompletedTask);
        SelectedAppsEstimateTests.SetField(commands, "_api", api);

        CommandResponse read = await commands.HandleCommandAsync(
            new CommandRequest { Id = "read", Type = command }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        StatusData status = Assert.IsType<StatusData>((await commands.HandleCommandAsync(
            new CommandRequest { Id = "status", Type = "status" }, CancellationToken.None)).Data);
        Exception? signIn = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        List<string> problems = new List<string>();
        if (read.ErrorCode != "auth-lost" || !read.RequiresLogin)
        {
            problems.Add($"the read answered errorCode={read.ErrorCode ?? "null"}, requiresLogin={read.RequiresLogin}, error={read.Error}");
        }
        if (status.IsLoggedIn) { problems.Add("the daemon still says it is signed in"); }
        if (!presented.Presented.Task.IsCompleted) { problems.Add("the new sign-in offered no code"); }
        if (signIn != null) { problems.Add($"the new sign-in failed: {signIn.Message}"); }
        Assert.True(problems.Count == 0, string.Join("; ", problems));
        Assert.False(account.TokensAreExpired());
    }

    // Refuses the saved account at one address, until a sign-in with a device code brings another account.
    private sealed class RefusedAccountHandler(HttpMessageHandler inner, string refusingHost) : DelegatingHandler(inner)
    {
        private bool _otherAccount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == refusingHost && !_otherAccount)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"Identity":"0","XErr":2148916227,"Message":"","Redirect":""}""")
                };
            }
            if (uri.AbsolutePath.EndsWith("oauth20_connect.srf", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"device_code":"test-device","user_code":"TESTCODE","verification_uri":"https://www.microsoft.com/link","interval":1,"expires_in":900}""")
                };
            }
            if (uri.Host == "login.live.com")
            {
                string form = await request.Content!.ReadAsStringAsync(cancellationToken);
                _otherAccount |= form.Contains("device_code=", StringComparison.Ordinal);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}

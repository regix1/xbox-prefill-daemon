using System.Text.Json;
using XboxPrefill.Api;

namespace XboxPrefill.Test;

public sealed class LoginFailureCodeTests
{
    [Fact]
    public void FailedLoginPush_CarriesLoginFailedCode()
    {
        var json = JsonSerializer.Serialize(
            new AuthStateEvent("awaiting-login", "Login failed: x", errorCode: "login-failed"),
            DaemonSerializationContext.Default.SocketEventAuthStateData);

        using var document = JsonDocument.Parse(json);
        Assert.Equal("login-failed", document.RootElement.GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public void OtherAuthStatePush_OmitsErrorCode()
    {
        var json = JsonSerializer.Serialize(
            new AuthStateEvent("awaiting-login", "Login canceled - ready for new attempt"),
            DaemonSerializationContext.Default.SocketEventAuthStateData);

        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.GetProperty("data").TryGetProperty("errorCode", out _));
    }
}

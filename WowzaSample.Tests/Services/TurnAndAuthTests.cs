using WowzaSample.Services;

using Xunit;

namespace WowzaSample.Tests.Services;

/// <summary>N11: TURN REST credential generation + optional-password gate.</summary>
public class TurnAndAuthTests
{
    [Fact]
    public void Enabled_OnlyWithKey()
    {
        Assert.False(TurnCredentialService.Enabled(null));
        Assert.False(TurnCredentialService.Enabled("  "));
        Assert.True(TurnCredentialService.Enabled("secret"));
    }

    [Fact]
    public void Generate_ProducesDeterministicVerifiablePair()
    {
        var (username, credential, expires) =
            TurnCredentialService.Generate("topsecret", "alice", TimeSpan.FromMinutes(30));

        // aezt format: "EXPIRY:username"
        var parts = username.Split(':');
        Assert.Equal(2, parts.Length);
        Assert.Equal("alice", parts[1]);
        Assert.True(long.Parse(parts[0]) > DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.True(expires > 0);

        // Independent recomputation of RFC 9304 HMAC-SHA1(username, secret).
        using var hmac = new System.Security.Cryptography.HMACSHA1(
            System.Text.Encoding.UTF8.GetBytes("topsecret"));
        var expected = Convert.ToBase64String(
            hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(username)));
        Assert.Equal(expected, credential);
    }

    [Fact]
    public void PasswordOk_UnsetAcceptsAnything_SetRequiresMatch()
    {
        // demo mode: empty configured → whatever the client sends
        Assert.True(AuthPolicy.PasswordOk(null, null));
        Assert.True(AuthPolicy.PasswordOk("", "whatever"));

        // enforced mode: exact match only
        Assert.True(AuthPolicy.PasswordOk("s3cret", "s3cret"));
        Assert.False(AuthPolicy.PasswordOk("s3cret", "S3cret"));
        Assert.False(AuthPolicy.PasswordOk("s3cret", null));
    }
}

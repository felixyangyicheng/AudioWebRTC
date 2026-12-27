using System.Security.Cryptography;
using System.Text;

namespace WowzaSample.Services;

/// <summary>
/// N11: TURN REST API (RFC 9304 aezt-style) ephemeral credentials. When
/// <c>Turn:ApiKey</c> is configured the browser fetches short-lived creds from
/// /api/turn-credentials instead of receiving a long-lived shared password in
/// the page HTML (S1's completion). D23: internal; tests reach it via
/// InternalsVisibleTo.
/// </summary>
internal static class TurnCredentialService
{
    /// <summary>HMAC secret shared with the TURN server (coturn use-auth-secret).</summary>
    public static bool Enabled(string? apiKey) => !string.IsNullOrWhiteSpace(apiKey);

    /// <summary>Generate a time-boxed credential pair for a username.</summary>
    public static (string Username, string Credential, long ExpiresUnix) Generate(
        string apiKey, string who, TimeSpan ttl)
    {
        var expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (long)ttl.TotalSeconds;
        var username = $"{expires}:{who}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(apiKey));
        var credential = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(username)));
        return (username, credential, expires);
    }
}

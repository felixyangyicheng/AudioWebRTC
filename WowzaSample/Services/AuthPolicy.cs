namespace WowzaSample.Services;

/// <summary>N11: sign-in password policy helper (public for tests).</summary>
public static class AuthPolicy
{
    /// <summary>Empty configured password = demo mode (anything accepted).</summary>
    public static bool PasswordOk(string? configured, string? provided)
        => string.IsNullOrEmpty(configured) ||
           string.Equals(configured, provided, StringComparison.Ordinal);
}

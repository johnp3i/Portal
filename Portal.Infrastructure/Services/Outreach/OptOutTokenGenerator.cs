using System.Security.Cryptography;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Opt_Out_Token values (R20.2): 32 random bytes as URL-safe Base64 without padding (43
/// characters). A random lookup key, not a signed value, so links keep working if the Data
/// Protection key ring changes. Contains no personal data and never expires.
/// </summary>
public static class OptOutTokenGenerator
{
    public static string NewToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Cheap shape check before a database lookup; rejects anything that cannot be a token.</summary>
    public static bool IsWellFormed(string? token) =>
        token is { Length: 43 } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

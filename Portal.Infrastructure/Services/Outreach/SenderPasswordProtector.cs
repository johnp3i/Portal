using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Encrypts Sender_Account passwords with ASP.NET Core Data Protection (R3.1, R31). The key ring
/// persistence is left exactly as it is today (R31.1). Decrypt is for the mail sender, the
/// connection test and the phase D IMAP client only; no controller or view may call it.
/// </summary>
public interface ISenderPasswordProtector
{
    string Protect(string plainTextPassword);

    /// <summary>Returns false when the ciphertext cannot be decrypted (for example a lost key ring, R31.4).</summary>
    bool TryUnprotect(string? cipherText, out string plainTextPassword);
}

public class SenderPasswordProtector : ISenderPasswordProtector
{
    /// <summary>Dedicated purpose; never reuse StripeApiKeys.v1 or any other consumer's purpose (R31.2).</summary>
    public const string Purpose = "Outreach.SenderPassword.v1";

    private readonly IDataProtector _protector;

    public SenderPasswordProtector(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector(Purpose);
    }

    public string Protect(string plainTextPassword)
    {
        if (string.IsNullOrEmpty(plainTextPassword))
            throw new ArgumentException("The password to protect cannot be empty.", nameof(plainTextPassword));

        return _protector.Protect(plainTextPassword);
    }

    public bool TryUnprotect(string? cipherText, out string plainTextPassword)
    {
        plainTextPassword = string.Empty;
        if (string.IsNullOrEmpty(cipherText))
            return false;

        try
        {
            plainTextPassword = _protector.Unprotect(cipherText);
            return true;
        }
        catch (CryptographicException ex)
        {
            // Never log the ciphertext or key material (R31.3); the caller records a safe error.
            return false;
        }
    }
}

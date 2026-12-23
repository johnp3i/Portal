using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Encrypts the password of a Separate reply mailbox (R34.3). It has its own purpose, so a ciphertext
/// of one protector can never be opened with the other. Decrypt is for the connection test and the
/// inbox reader only; no controller or view may call it.
/// </summary>
public interface IReplyMailboxPasswordProtector
{
    string Protect(string plainTextPassword);

    /// <summary>Returns false when the ciphertext cannot be decrypted (for example a lost key ring).</summary>
    bool TryUnprotect(string? cipherText, out string plainTextPassword);
}

public class ReplyMailboxPasswordProtector : IReplyMailboxPasswordProtector
{
    public const string Purpose = "Outreach.ReplyMailbox.v1";

    private readonly IDataProtector _protector;

    public ReplyMailboxPasswordProtector(IDataProtectionProvider provider)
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
            // Never log the ciphertext or key material; the caller records a safe error.
            return false;
        }
    }
}

using System.Text.RegularExpressions;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>How the local part of a prospect address is classified (R8.10). Information only, never blocking.</summary>
public enum LocalPartKind
{
    RoleBased,
    Named
}

/// <summary>
/// Pure email address helpers for the outreach module (no I/O): normalisation, format validation,
/// domain extraction, free webmail detection (R8.9) and role-based or named classification (R8.10).
/// </summary>
public static class EmailAddressHelper
{
    public const int MaxAddressLength = 254;

    private const int MaxLocalPartLength = 64;

    // One @, no whitespace, a dotted domain of letters, digits and hyphens, no empty labels.
    private static readonly Regex AddressPattern = new(
        @"^[^@\s""(),:;<>\[\]\\]+@(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Trimmed, lower-cased address, or null when the input is null or blank. Idempotent.
    /// Matches the back-fill of migration 236 (LOWER(LTRIM(RTRIM(Email)))).
    /// </summary>
    public static string? Normalize(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return null;

        return email.Trim().ToLowerInvariant();
    }

    /// <summary>True for local-part@domain within 254 characters (R8.1 a). Checks the normalised form.</summary>
    public static bool IsValidFormat(string? email)
    {
        var normalized = Normalize(email);
        if (normalized == null || normalized.Length > MaxAddressLength)
            return false;

        var at = normalized.IndexOf('@');
        if (at <= 0 || at > MaxLocalPartLength)
            return false;

        var local = normalized[..at];
        if (local.StartsWith('.') || local.EndsWith('.') || local.Contains(".."))
            return false;

        return AddressPattern.IsMatch(normalized);
    }

    /// <summary>The normalised domain after the last @, or null.</summary>
    public static string? GetDomain(string? email)
    {
        var normalized = Normalize(email);
        if (normalized == null)
            return null;

        var at = normalized.LastIndexOf('@');
        return at >= 0 && at < normalized.Length - 1 ? normalized[(at + 1)..] : null;
    }

    /// <summary>The normalised local part before the last @, or null.</summary>
    public static string? GetLocalPart(string? email)
    {
        var normalized = Normalize(email);
        if (normalized == null)
            return null;

        var at = normalized.LastIndexOf('@');
        return at > 0 ? normalized[..at] : null;
    }

    /// <summary>True when the domain is on the configured free webmail list (exact domain match).</summary>
    public static bool IsFreeMailDomain(string? email, IReadOnlyCollection<string> freeMailDomains)
    {
        var domain = GetDomain(email);
        return domain != null && freeMailDomains.Contains(domain, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Role-based when the local part (ignoring a "+tag") is on the configured list, for example
    /// info or sales; otherwise named. A named address is personal data in a corporate context.
    /// </summary>
    public static LocalPartKind ClassifyLocalPart(string? email, IReadOnlyCollection<string> roleBasedLocalParts)
    {
        var local = GetLocalPart(email);
        if (local == null)
            return LocalPartKind.Named;

        var plus = local.IndexOf('+');
        if (plus > 0)
            local = local[..plus];

        return roleBasedLocalParts.Contains(local, StringComparer.OrdinalIgnoreCase)
            ? LocalPartKind.RoleBased
            : LocalPartKind.Named;
    }
}
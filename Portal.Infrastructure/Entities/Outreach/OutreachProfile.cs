namespace Portal.Infrastructure.Entities.Outreach;

/// <summary>
/// The sender's legal identity used by the footer and the opt-out page (R4).
/// Schema: [outreach].[OutreachProfile]. There is no registration number column: it is read from
/// [portal].[BusinessProfile].CompanyRegistrationNumber at render time (R4.2).
/// </summary>
public class OutreachProfile
{
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public string ProfileName { get; set; } = null!;

    /// <summary>The product promoted, for example Chaplin Pro.</summary>
    public string PlatformName { get; set; } = null!;

    /// <summary>The sender and data controller.</summary>
    public string LegalEntityName { get; set; } = null!;

    public string? RegistrationJurisdiction { get; set; }

    public string? RegisteredOfficeAddress { get; set; }

    /// <summary>Business Prospecting Privacy Notice. Empty until published (R4.3).</summary>
    public string? PrivacyNoticeUrl { get; set; }

    public string? ContactEmail { get; set; }

    public string? ProductUrl { get; set; }

    public string OptOutWording { get; set; } = null!;

    /// <summary>Overrides OutreachOptions.OptOutBaseUrl when set.</summary>
    public string? OptOutBaseUrl { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}

using System.Net;
using System.Text;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Everything the composer needs; all values come from stored data, never from the AI text.</summary>
public record OutreachComposeInput
{
    public required string Subject { get; init; }
    public required string Body { get; init; }

    /// <summary>Outreach_Profile.PlatformName, the product promoted.</summary>
    public string? PlatformName { get; init; }
    public string? ProductUrl { get; init; }

    /// <summary>Sender_Account.Signature (plain text).</summary>
    public string? Signature { get; init; }

    public string? LegalEntityName { get; init; }
    public string? RegistrationJurisdiction { get; init; }
    public string? RegisteredOfficeAddress { get; init; }

    /// <summary>From BusinessProfile.CompanyRegistrationNumber; omitted when blank (R4.2).</summary>
    public string? CompanyRegistrationNumber { get; init; }

    /// <summary>Prospect.ResearchSourceUrl, disclosed in the footer.</summary>
    public string? ResearchSourceUrl { get; init; }
    public string? PrivacyNoticeUrl { get; init; }
    public string? ContactEmail { get; init; }

    /// <summary>The Opt_Out_Token URL of this message.</summary>
    public string? OptOutUrl { get; init; }
}

/// <summary>The assembled message parts. Subject is returned unchanged.</summary>
public record ComposedOutreachMessage(string Subject, string PlainTextBody, string HtmlBody);

/// <summary>
/// Pure assembly of an outreach email (R18), shared by the preview and the sender so the Operator
/// approves exactly what is sent. Order (R18.4): stored subject and body, one product link line,
/// the Signature, then the deterministic footer (R18.6) with exactly one opt-out link. The HTML
/// part uses only p, br and a elements and carries the same links and footer text (R18.2).
/// The footer wording is pending legal review (R18.10).
/// </summary>
public static class OutreachMessageComposer
{
    /// <summary>
    /// Names of the elements that are missing for a compliant message (R18.7, R15.9): Signature,
    /// product link, every footer element of R18.6 and the opt-out link. The registration number is
    /// optional. Empty list means the message can be composed.
    /// </summary>
    public static IReadOnlyList<string> FindMissingElements(OutreachComposeInput input)
    {
        var missing = new List<string>();

        void Require(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
                missing.Add(name);
        }

        Require(input.Signature, "Signature");
        Require(input.PlatformName, "Platform name");
        RequireAbsoluteUrl(input.ProductUrl, "Product URL", missing);
        Require(input.LegalEntityName, "Legal entity name");
        Require(input.RegistrationJurisdiction, "Registration jurisdiction");
        Require(input.RegisteredOfficeAddress, "Registered office address");
        RequireAbsoluteUrl(input.ResearchSourceUrl, "Research source", missing);
        RequireAbsoluteUrl(input.PrivacyNoticeUrl, "Privacy notice URL", missing);
        if (!EmailAddressHelper.IsValidFormat(input.ContactEmail))
            missing.Add("Contact email");
        RequireAbsoluteUrl(input.OptOutUrl, "Opt-out link", missing);

        return missing;
    }

    /// <summary>
    /// Builds the plain text and HTML bodies. Throws when any element of
    /// <see cref="FindMissingElements"/> is missing, so an incomplete message is never produced.
    /// </summary>
    public static ComposedOutreachMessage Compose(OutreachComposeInput input)
    {
        var missing = FindMissingElements(input);
        if (missing.Count > 0)
            throw new InvalidOperationException("Outreach message is missing: " + string.Join(", ", missing) + ".");

        var body = OutreachTextRules.NormalizeLineEndings(input.Body).Trim('\n');
        var signature = OutreachTextRules.NormalizeLineEndings(input.Signature).Trim('\n');
        var footer = BuildFooterLines(input);

        var plain = new StringBuilder();
        plain.Append(body).Append("\n\n");
        plain.Append(input.PlatformName!.Trim()).Append(": ").Append(input.ProductUrl!.Trim()).Append("\n\n");
        plain.Append(signature).Append("\n\n");
        plain.Append("--\n");
        foreach (var line in footer)
            plain.Append(line.PlainText).Append('\n');

        var html = new StringBuilder();
        foreach (var paragraph in SplitParagraphs(body))
            html.Append("<p>").Append(EncodeLines(paragraph)).Append("</p>");
        html.Append("<p>").Append(Encode(input.PlatformName!.Trim())).Append(": ")
            .Append(Anchor(input.ProductUrl!.Trim(), input.ProductUrl!.Trim())).Append("</p>");
        html.Append("<p>").Append(EncodeLines(signature)).Append("</p>");
        html.Append("<p>");
        for (var i = 0; i < footer.Count; i++)
        {
            if (i > 0)
                html.Append("<br>");
            html.Append(footer[i].Html);
        }
        html.Append("</p>");

        return new ComposedOutreachMessage(input.Subject, plain.ToString().TrimEnd('\n') + "\n", html.ToString());
    }

    private sealed record FooterLine(string PlainText, string Html);

    private static List<FooterLine> BuildFooterLines(OutreachComposeInput input)
    {
        var entity = input.LegalEntityName!.Trim();
        var jurisdiction = input.RegistrationJurisdiction!.Trim();
        var office = input.RegisteredOfficeAddress!.Trim();
        var number = string.IsNullOrWhiteSpace(input.CompanyRegistrationNumber) ? null : input.CompanyRegistrationNumber.Trim();
        var platform = input.PlatformName!.Trim();
        var source = input.ResearchSourceUrl!.Trim();
        var optOut = input.OptOutUrl!.Trim();
        var privacy = input.PrivacyNoticeUrl!.Trim();
        var contact = EmailAddressHelper.Normalize(input.ContactEmail)!;

        var identity = number == null
            ? $"{entity}, registered in {jurisdiction}. Registered office: {office}."
            : $"{entity}, registered in {jurisdiction}, company number {number}. Registered office: {office}.";

        var lines = new List<FooterLine>
        {
            new(identity, Encode(identity)),
            new($"This email is a commercial introduction to {platform}.",
                Encode($"This email is a commercial introduction to {platform}.")),
            new($"We obtained your business contact details from publicly available business information at {source}.",
                Encode("We obtained your business contact details from publicly available business information at ") + Anchor(source, source) + "."),
            new($"To stop receiving these emails, use this link: {optOut} or simply reply to this email. Opt-outs are honoured immediately.",
                Encode("To stop receiving these emails, ") + Anchor(optOut, "use this link") +
                Encode(" or simply reply to this email. Opt-outs are honoured immediately.")),
            new($"Privacy notice: {privacy}", Encode("Privacy notice: ") + Anchor(privacy, privacy)),
            new($"Contact: {contact}", Encode($"Contact: {contact}"))
        };
        return lines;
    }

    private static void RequireAbsoluteUrl(string? value, string name, List<string> missing)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            missing.Add(name);
    }

    private static IEnumerable<string> SplitParagraphs(string text) =>
        text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(paragraph => paragraph.Trim('\n'))
            .Where(paragraph => paragraph.Trim().Length > 0);

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static string EncodeLines(string text) => string.Join("<br>", text.Split('\n').Select(Encode));

    private static string Anchor(string href, string label) =>
        $"<a href=\"{WebUtility.HtmlEncode(href)}\">{Encode(label)}</a>";
}
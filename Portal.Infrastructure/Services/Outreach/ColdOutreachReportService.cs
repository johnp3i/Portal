using System.Globalization;
using System.Net;
using System.Text;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Everything one Cold Outreach Daily Report shows (R37.3, R37.4).</summary>
public record ColdOutreachReport
{
    public string BusinessName { get; init; } = string.Empty;

    /// <summary>The business-local day the report covers ("yesterday").</summary>
    public DateOnly ReportDate { get; init; }

    public ColdOutreachDayFigures Day { get; init; } = new();
    public ColdOutreachTotals Totals { get; init; } = new(0, 0, 0, 0);
    public List<string> Attention { get; init; } = new();
    public int WaitingNow { get; init; }
    public bool IsTest { get; init; }

    /// <summary>
    /// Nothing happened and nothing needs attention (R37.6): no email accepted, failed or Unknown,
    /// no outcome, no new suppression and no open item.
    /// </summary>
    public bool IsEmpty =>
        Day.AcceptedReal + Day.AcceptedDryRun + Day.Failed + Day.Unknown == 0
        && Day.OutcomesRecorded == 0
        && Day.NewSuppressions == 0
        && Attention.Count == 0;

    public static decimal? Rate(int part, int whole) => whole == 0 ? null : Math.Round(part * 100m / whole, 1);
}

/// <summary>
/// Builds the Cold Outreach Daily Report (task 16b, R37): the figures of one business-local day,
/// the totals since the start for real emails, the open items and today's queue. The HTML is plain
/// and self-contained: no images, no tracking, no message bodies, only prospect and company names.
/// </summary>
public class ColdOutreachReportService
{
    private readonly ColdOutreachReportRepository _repository;

    public ColdOutreachReportService(ColdOutreachReportRepository repository)
    {
        _repository = repository;
    }

    /// <summary>
    /// The report of <paramref name="reportDate"/>, a business-local day given as the UTC range
    /// [<paramref name="fromUtc"/>, <paramref name="toUtc"/>).
    /// </summary>
    public async Task<ColdOutreachReport> BuildAsync(int businessId, string businessName, DateOnly reportDate,
        DateTime fromUtc, DateTime toUtc, bool isPlatformPaused, bool isTest)
    {
        try
        {
            var attention = new List<string>();
            if (isPlatformPaused)
                attention.Add("All outreach sending is paused by a Super Admin. Nothing is sent until it is resumed.");

            foreach (var row in await _repository.GetAttentionAsync(businessId, fromUtc, toUtc))
            {
                attention.Add(row.Kind switch
                {
                    ColdOutreachReportRepository.AttentionCampaignPaused => $"Campaign \"{row.Name}\": email is paused.",
                    ColdOutreachReportRepository.AttentionSenderPaused => $"Sender {row.Name} is paused{(string.IsNullOrWhiteSpace(row.Detail) ? "." : ": " + row.Detail)}",
                    ColdOutreachReportRepository.AttentionUnknown => $"Campaign \"{row.Name}\": {row.Detail} email(s) are Unknown. Check the sent folder and record them.",
                    _ => $"{row.Detail} from {row.Name}: answer it."
                });
            }

            return new ColdOutreachReport
            {
                BusinessName = businessName,
                ReportDate = reportDate,
                Day = await _repository.GetDayFiguresAsync(businessId, fromUtc, toUtc),
                Totals = await _repository.GetTotalsAsync(businessId),
                Attention = attention,
                WaitingNow = await _repository.GetWaitingCountAsync(businessId),
                IsTest = isTest
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>For example "Cold outreach · Wed 16 Dec 2026 · 6 sent, 1 reply, 1 opt-out".</summary>
    public static string Subject(ColdOutreachReport report)
    {
        var day = report.Day;
        var replies = day.PositiveReplies + day.Questions + day.NeutralReplies;
        var optOuts = day.OptOutsPage + day.OptOutsReply;
        var parts = new List<string> { $"{day.AcceptedReal} sent" };
        if (replies > 0) parts.Add(replies == 1 ? "1 reply" : $"{replies} replies");
        if (optOuts > 0) parts.Add(optOuts == 1 ? "1 opt-out" : $"{optOuts} opt-outs");
        if (day.HardBounces > 0) parts.Add(day.HardBounces == 1 ? "1 hard bounce" : $"{day.HardBounces} hard bounces");
        if (report.Attention.Count > 0) parts.Add($"{report.Attention.Count} to check");

        var subject = $"Cold outreach · {report.ReportDate.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture)} · {string.Join(", ", parts)}";
        return report.IsTest ? "[Test] " + subject : subject;
    }

    /// <summary>The email body. Every value is HTML-encoded; <paramref name="portalBaseUrl"/> builds the two links.</summary>
    public static string BuildHtml(ColdOutreachReport report, string portalBaseUrl)
    {
        static string E(string text) => WebUtility.HtmlEncode(text);
        static string RateText(int part, int whole) =>
            ColdOutreachReport.Rate(part, whole) is { } rate ? $"{rate.ToString("0.#", CultureInfo.InvariantCulture)}% ({part})" : "—";

        var day = report.Day;
        var totals = report.Totals;
        var baseUrl = (portalBaseUrl ?? string.Empty).TrimEnd('/');

        var html = new StringBuilder();
        html.Append(@"<!DOCTYPE html><html lang=""en""><head><meta charset=""UTF-8"" /><meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" /></head>");
        // Table layout: Outlook ignores padding on div and p, but honours it on table cells, so the
        // card's inner spacing lives on a td and every block inherits the same left edge.
        html.Append(@"<body style=""margin:0;padding:0;background:#F7FAFC;font-family:'Segoe UI',Roboto,Arial,sans-serif;color:#0B1B28;"">");
        html.Append(@"<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" bgcolor=""#F7FAFC"" style=""background:#F7FAFC;""><tr><td align=""center"" style=""padding:24px 12px;"">");
        html.Append(@"<table role=""presentation"" width=""640"" cellpadding=""0"" cellspacing=""0"" bgcolor=""#ffffff"" style=""width:640px;max-width:100%;background:#ffffff;border:1px solid #e3ebf2;border-radius:16px;"">");
        html.Append(@"<tr><td align=""left"" style=""padding:28px 32px;text-align:left;"">");
        html.Append(@"<div style=""font-size:11px;font-weight:800;letter-spacing:.12em;text-transform:uppercase;color:#0B4E89;"">Cold outreach daily report</div>");
        html.Append($@"<h1 style=""font-size:22px;margin:8px 0 4px;"">{E(report.BusinessName)}</h1>");
        if (report.IsTest)
            html.Append(@"<table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""margin:10px 0 0;""><tr><td bgcolor=""#eaf6fc"" style=""padding:9px 14px;background:#eaf6fc;border-radius:10px;color:#0B4E89;font-size:13px;font-weight:700;"">Test report sent from the Digital Assistants page.</td></tr></table>");

        html.Append(Heading($"Yesterday, {report.ReportDate.ToString("dddd d MMMM", CultureInfo.InvariantCulture)} (business time)"));
        html.Append(Table(new[]
        {
            ("Real emails accepted by the mail server", day.AcceptedReal.ToString(CultureInfo.InvariantCulture)),
            ("Dry-run emails accepted (test mailboxes)", day.AcceptedDryRun.ToString(CultureInfo.InvariantCulture)),
            ("Failed", day.Failed.ToString(CultureInfo.InvariantCulture)),
            ("Unknown", day.Unknown.ToString(CultureInfo.InvariantCulture)),
            ("Positive replies", day.PositiveReplies.ToString(CultureInfo.InvariantCulture)),
            ("Questions", day.Questions.ToString(CultureInfo.InvariantCulture)),
            ("Neutral replies", day.NeutralReplies.ToString(CultureInfo.InvariantCulture)),
            ("Negative replies", day.NegativeReplies.ToString(CultureInfo.InvariantCulture)),
            ("Opt-outs from the page", day.OptOutsPage.ToString(CultureInfo.InvariantCulture)),
            ("Opt-outs by reply", day.OptOutsReply.ToString(CultureInfo.InvariantCulture)),
            ("Hard bounces", day.HardBounces.ToString(CultureInfo.InvariantCulture))
        }));

        html.Append(Heading("Since the start (real emails)"));
        html.Append(Table(new[]
        {
            ("Prospects contacted", totals.Contacted.ToString(CultureInfo.InvariantCulture)),
            ("Reply rate (positive, question, neutral)", RateText(totals.RepliedProspects, totals.Contacted)),
            ("Opt-out rate", RateText(totals.OptOuts, totals.Contacted)),
            ("Hard bounce rate", RateText(totals.HardBounces, totals.Contacted))
        }));

        html.Append(Heading("Needs your attention"));
        if (report.Attention.Count == 0)
            html.Append(@"<p style=""margin:4px 0 0;font-size:14px;color:#3D4F5F;"">Nothing. Everything is running.</p>");
        else
        {
            html.Append(@"<ul style=""margin:4px 0 0 18px;padding:0;"">");
            foreach (var item in report.Attention)
                html.Append($@"<li style=""margin:6px 0;font-size:14px;line-height:1.5;color:#8E3434;"">{E(item)}</li>");
            html.Append("</ul>");
        }

        html.Append(Heading("Today"));
        html.Append($@"<p style=""margin:4px 0 0;font-size:14px;color:#3D4F5F;"">{report.WaitingNow} approved email(s) waiting to be sent.</p>");

        if (baseUrl.Length > 0)
            html.Append($@"<p style=""margin:22px 0 0;font-size:13px;color:#5E7385;"">Open the <a href=""{E(baseUrl + "/Outreach/EmailLog")}"" style=""color:#0D5EA6;font-weight:700;"">Email log</a> or the <a href=""{E(baseUrl + "/Outreach/Suppressions")}"" style=""color:#0D5EA6;font-weight:700;"">Suppression list</a>.</p>");
        html.Append(@"<p style=""margin:12px 0 0;font-size:12px;color:#73889A;"">You get this report because the Cold Outreach Daily Report is switched on in Digital Assistants. Counts use your business time zone.</p>");
        html.Append("</td></tr></table></td></tr></table></body></html>");
        return html.ToString();

        static string Heading(string text) =>
            $@"<h2 style=""font-size:15px;margin:22px 0 8px;color:#0B1B28;"">{WebUtility.HtmlEncode(text)}</h2>";

        // A narrow table (fixed width, so the number stays next to its label in every mail client),
        // one figure per row, alternate rows shaded. Labels and values are encoded.
        static string Table(IEnumerable<(string Label, string Value)> rows)
        {
            var table = new StringBuilder(@"<table role=""presentation"" width=""440"" cellpadding=""0"" cellspacing=""0"" style=""width:440px;max-width:100%;border-collapse:collapse;border:1px solid #e3ebf2;"">");
            var index = 0;
            foreach (var (label, value) in rows)
            {
                var background = index++ % 2 == 0 ? "#ffffff" : "#f3f7fa";
                var isZero = value is "0" or "—";
                table.Append($@"<tr style=""background:{background};""><td style=""padding:7px 12px;font-size:14px;color:#3D4F5F;"">{WebUtility.HtmlEncode(label)}</td><td width=""90"" style=""width:90px;padding:7px 12px;font-size:14px;font-weight:700;text-align:right;color:{(isZero ? "#9AA9B6" : "#0B1B28")};"">{WebUtility.HtmlEncode(value)}</td></tr>");
            }
            return table.Append("</table>").ToString();
        }
    }
}

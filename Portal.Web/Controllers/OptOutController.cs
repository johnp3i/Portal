using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Models.Outreach;

namespace Portal.Web.Controllers;

/// <summary>
/// The public opt-out page at /o/{token} (R20, design "Opt-out"). No login, no cookies, no analytics,
/// and not gated by plan or grant, so a recipient can always opt out. GET records nothing; POST
/// records. CSRF protection without cookies: the form carries a time-limited nonce bound to the
/// token (purpose Outreach.OptOutConfirm.v1, 30 minutes, R20.15). The one exception is the RFC 8058
/// one-click POST ("List-Unsubscribe=One-Click") sent by the mail client's own Unsubscribe button,
/// which needs no nonce and suppresses the address only. Both actions share the
/// per-client rate limit "outreach-optout" (R20.13). The token is never logged.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[EnableRateLimiting(RateLimitPolicy)]
[Route("o")]
public class OptOutController : Controller
{
    public const string RateLimitPolicy = "outreach-optout";
    private const string NoncePurpose = "Outreach.OptOutConfirm.v1";
    private static readonly TimeSpan NonceLifetime = TimeSpan.FromMinutes(30);

    private readonly OptOutService _optOutService;
    private readonly ITimeLimitedDataProtector _nonceProtector;
    private readonly OutreachOptions _options;
    private readonly ILogger<OptOutController> _logger;

    public OptOutController(
        OptOutService optOutService,
        IDataProtectionProvider dataProtectionProvider,
        OutreachOptions options,
        ILogger<OptOutController> logger)
    {
        _optOutService = optOutService;
        _nonceProtector = dataProtectionProvider.CreateProtector(NoncePurpose).ToTimeLimitedDataProtector();
        _options = options;
        _logger = logger;
    }

    // GET /o/{token}
    [HttpGet("{token}")]
    public async Task<IActionResult> Index(string token)
    {
        SetPrivacyHeaders();
        try
        {
            var info = await _optOutService.GetPageAsync(token);
            if (!info.IsValid)
                return Neutral();

            return View("Index", new OptOutViewModel
            {
                State = OptOutPageState.Confirm,
                Info = info,
                Token = token,
                Nonce = _nonceProtector.Protect(token, NonceLifetime)
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opt-out page could not be loaded.");
            return Error(null);
        }
    }

    // POST /o/{token}
    [HttpPost("{token}")]
    public async Task<IActionResult> Confirm(string token, [FromForm] string? nonce, [FromForm] bool includeDomain, [FromForm] string? reason,
        [FromForm(Name = "List-Unsubscribe")] string? listUnsubscribe)
    {
        SetPrivacyHeaders();
        OptOutPageInfo info;
        try
        {
            info = await _optOutService.GetPageAsync(token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Opt-out confirmation could not load the link.");
            return Error(null);
        }

        if (!info.IsValid)
            return Neutral();

        // RFC 8058 one-click: the mail client's own Unsubscribe button POSTs "List-Unsubscribe=One-Click"
        // with no nonce and no user interaction. The unguessable token is the authorisation, so the
        // address (never the domain) is suppressed. A dry-run token still writes nothing.
        if (IsOneClick(listUnsubscribe))
            return await OneClickAsync(token);

        // R20.15: a missing, expired or foreign nonce records nothing; the page is shown again with a fresh one.
        if (!IsNonceValid(nonce, token))
        {
            return View("Index", new OptOutViewModel
            {
                State = OptOutPageState.Confirm,
                Info = info,
                Token = token,
                Nonce = _nonceProtector.Protect(token, NonceLifetime),
                Notice = "This page was open for too long, so nothing was recorded yet. Please confirm again."
            });
        }

        try
        {
            var result = await _optOutService.ConfirmAsync(token, includeDomain, reason, DateTime.UtcNow);
            if (result.Outcome == OptOutConfirmOutcome.Invalid)
                return Neutral();

            if (result.IsAddressCreated || result.IsDomainCreated)
                _logger.LogInformation("Opt-out recorded: address {IsAddress}, domain {IsDomain}, {Cancelled} unsent message(s) cancelled.",
                    result.IsAddressCreated, result.IsDomainCreated, result.CancelledMessages);

            return View("Index", new OptOutViewModel { State = OptOutPageState.Done, Info = info });
        }
        catch (Exception ex)
        {
            // R20.12: everything was rolled back; never show "you will not be contacted again".
            _logger.LogError(ex, "Opt-out could not be recorded; the request was rolled back.");
            return Error(info.ContactEmail);
        }
    }

    public const string OneClickValue = "One-Click";

    private static bool IsOneClick(string? listUnsubscribe) =>
        string.Equals(listUnsubscribe?.Trim(), OneClickValue, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Records a one-click opt-out and answers with a short plain-text 200, which is all a mail
    /// provider reads. A failure answers 500, so nothing claims the opt-out was recorded (R20.12).
    /// </summary>
    private async Task<IActionResult> OneClickAsync(string token)
    {
        try
        {
            var result = await _optOutService.ConfirmAsync(token, includeDomain: false, reason: null, DateTime.UtcNow);
            if (result.Outcome == OptOutConfirmOutcome.Invalid)
                return Neutral();

            if (result.IsAddressCreated)
                _logger.LogInformation("One-click opt-out recorded: {Cancelled} unsent message(s) cancelled.", result.CancelledMessages);

            return Content("You have been unsubscribed. You will not receive further marketing emails from us.", "text/plain; charset=utf-8");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "One-click opt-out could not be recorded; the request was rolled back.");
            return StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    private bool IsNonceValid(string? nonce, string token)
    {
        if (string.IsNullOrEmpty(nonce))
            return false;
        try
        {
            return string.Equals(_nonceProtector.Unprotect(nonce), token, StringComparison.Ordinal);
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            return false;
        }
    }

    /// <summary>The same page for every invalid or malformed link (R20.11).</summary>
    private IActionResult Neutral() => View("Index", new OptOutViewModel
    {
        State = OptOutPageState.Invalid,
        Info = OptOutPageInfo.Invalid,
        FallbackContactEmail = string.IsNullOrWhiteSpace(_options.OptOutContactEmail) ? null : _options.OptOutContactEmail.Trim()
    });

    private IActionResult Error(string? contactEmail)
    {
        Response.StatusCode = StatusCodes.Status500InternalServerError;
        return View("Index", new OptOutViewModel
        {
            State = OptOutPageState.Error,
            Info = OptOutPageInfo.Invalid,
            FallbackContactEmail = contactEmail ?? (string.IsNullOrWhiteSpace(_options.OptOutContactEmail) ? null : _options.OptOutContactEmail.Trim())
        });
    }

    /// <summary>Not cached, not indexed, and the token is never sent on as a referrer.</summary>
    private void SetPrivacyHeaders()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }
}

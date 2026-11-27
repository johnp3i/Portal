namespace Portal.Web.Services;

/// <summary>
/// Remembers a list page's filters between visits ("inspection" usage: open a document, come back,
/// and the list is still filtered). Server-side, in a cookie holding the last-used query string;
/// the same approach as the Purchases page.
///
/// Rules (all decided from the request, no client script):
///  - "?reset=1"            -> forget the saved filters and redirect to the bare list.
///  - bare request (no query at all, e.g. the sidebar link or a "back to list" link)
///                          -> restore the saved filters with a single redirect.
///  - request with a query  -> an explicit choice. Save it when at least one value is non-empty;
///                             clear the saved filters when every value is empty (the user cleared
///                             all fields and pressed Filter).
/// </summary>
public static class ListFilterMemory
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// Applies the rules above. Returns a relative URL to redirect to, or null to render normally.
    /// Safe to call with a null context (unit tests construct controllers without one).
    /// </summary>
    public static string? Apply(HttpContext? http, string cookieName, string listPath)
    {
        if (http == null) return null;

        var request = http.Request;
        var response = http.Response;

        if (request.Query.ContainsKey("reset"))
        {
            response.Cookies.Delete(cookieName);
            return listPath;
        }

        var queryString = request.QueryString.Value;

        if (string.IsNullOrEmpty(queryString))
        {
            var saved = request.Cookies[cookieName];
            return IsSafeQuery(saved) ? listPath + saved : null;
        }

        var hasValue = request.Query.Any(q => q.Value.Any(v => !string.IsNullOrWhiteSpace(v)));
        if (hasValue)
        {
            response.Cookies.Append(cookieName, queryString,
                new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = request.IsHttps,
                    MaxAge = Lifetime
                });
        }
        else
        {
            response.Cookies.Delete(cookieName);
        }

        return null;
    }

    // A saved value is only reflected into a redirect if it is a pure, local query string: starts
    // with '?', no scheme, no path-changing sequences. Guards against a tampered cookie forcing an
    // off-site or path-changing redirect.
    private static bool IsSafeQuery(string? saved)
    {
        if (string.IsNullOrWhiteSpace(saved) || saved.Length < 2) return false;
        if (!saved.StartsWith('?')) return false;
        if (saved.Contains("//") || saved.Contains('\\')) return false;
        if (saved.Contains(':')) return false;
        if (saved.Contains('\r') || saved.Contains('\n')) return false;
        return true;
    }
}

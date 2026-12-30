namespace Portal.Infrastructure.Services;

/// <summary>
/// Turns a named period ("this_month", "last_year", "all", ...) into concrete dates, relative to
/// "today" in the business's time zone.
///
/// Why this exists: list pages remember their filters between visits. A quick range saved as fixed
/// dates comes back stale (a remembered "This Month" would restore last month's dates once the month
/// rolls over). Pages therefore keep the NAME of the range in the query string and call this resolver
/// on every request; only the "custom" range uses the dates the user typed.
///
/// Definitions match the quick ranges the Invoices and Quotations pages have always offered:
/// this_month  = 1st of this month to today
/// last_month  = the whole previous month
/// last_3/6    = the 1st of the month 3 / 6 months ago to today
/// this_year   = 1 Jan to today
/// last_year   = the whole previous year
/// all         = no bounds
/// custom      = the supplied dates
/// </summary>
public static class PeriodRangeResolver
{
    /// <summary>
    /// Resolves a range. <paramref name="emptyDefault"/> is used when no range and no dates were
    /// supplied (for example "this_month" on the Platform Sales page); leave it empty for "no period filter".
    /// Returns the effective From/To (null = unbounded) and the normalised range name
    /// ("" when there is no period filter at all).
    /// </summary>
    public static (DateOnly? From, DateOnly? To, string Range) Resolve(
        string? range, DateOnly? dateFrom, DateOnly? dateTo, DateOnly today, string emptyDefault = "")
    {
        var key = (range ?? string.Empty).Trim().ToLowerInvariant();

        switch (key)
        {
            case "this_month":
                return (new DateOnly(today.Year, today.Month, 1), today, key);

            case "last_month":
                var firstOfLast = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
                return (firstOfLast, firstOfLast.AddMonths(1).AddDays(-1), key);

            case "last_3":
                return (new DateOnly(today.Year, today.Month, 1).AddMonths(-3), today, key);

            case "last_6":
                return (new DateOnly(today.Year, today.Month, 1).AddMonths(-6), today, key);

            case "this_year":
                return (new DateOnly(today.Year, 1, 1), today, key);

            case "last_year":
                return (new DateOnly(today.Year - 1, 1, 1), new DateOnly(today.Year - 1, 12, 31), key);

            case "all":
                return (null, null, key);
        }

        // "custom", missing or unknown: use the dates the user supplied.
        if (dateFrom.HasValue || dateTo.HasValue)
        {
            // Tolerate swapped dates instead of silently returning nothing.
            if (dateFrom.HasValue && dateTo.HasValue && dateFrom.Value > dateTo.Value)
                return (dateTo, dateFrom, "custom");
            return (dateFrom, dateTo, "custom");
        }

        // An explicit "custom" with no dates means the user cleared both fields: no bounds.
        if (key == "custom")
            return (null, null, "all");

        // Nothing supplied: fall back to the page default, if it has one.
        if (!string.IsNullOrEmpty(emptyDefault) && !string.Equals(emptyDefault, key, StringComparison.Ordinal))
            return Resolve(emptyDefault, null, null, today);

        return (null, null, string.Empty);
    }
}

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Pure time, window, limit and backoff helpers (no I/O). Times are UTC in and out; local values
/// are computed in the Sender_Account's IANA timezone, so quota days restart at local midnight
/// including across daylight saving changes (R14.14).
/// </summary>
public static class OutreachSchedule
{
    /// <summary>Backoff for an unaccepted attempt without an SMTP reply (connect, TLS, timeout before data).</summary>
    public static readonly TimeSpan DefaultTransientInitialBackoff = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan DefaultTransientBackoffCap = TimeSpan.FromMinutes(15);

    /// <summary>Resolves an IANA (or Windows) timezone id; false when it is unknown (R2.13).</summary>
    public static bool TryGetTimeZone(string? timeZoneId, out TimeZoneInfo timeZone)
    {
        timeZone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(timeZoneId))
            return false;

        if (TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId.Trim(), out var found))
        {
            timeZone = found;
            return true;
        }

        return false;
    }

    public static bool IsValidTimeZone(string? timeZoneId) => TryGetTimeZone(timeZoneId, out _);

    /// <summary>The local date and time in <paramref name="timeZoneId"/>. Throws for an unknown id.</summary>
    public static DateTime ToLocal(DateTime utcNow, string timeZoneId)
    {
        if (!TryGetTimeZone(timeZoneId, out var timeZone))
            throw new ArgumentException($"Unknown timezone '{timeZoneId}'.", nameof(timeZoneId));

        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), timeZone);
    }

    /// <summary>The quota day: the local date in the sender's timezone.</summary>
    public static DateOnly GetLocalDate(DateTime utcNow, string timeZoneId) =>
        DateOnly.FromDateTime(ToLocal(utcNow, timeZoneId));

    /// <summary>Bit for a weekday in the Send_Window days mask: bit 0 Monday .. bit 6 Sunday.</summary>
    public static byte DayBit(DayOfWeek day) => (byte)(1 << (((int)day + 6) % 7));

    /// <summary>Monday to Friday, the pilot default (R14.10).</summary>
    public const byte WeekdaysMask = 0b0011111;

    /// <summary>
    /// True when <paramref name="utcNow"/> falls on a day of the mask and at or after the local start
    /// and strictly before the local end (R14.6). An end of 16:00 therefore rejects 16:00.
    /// </summary>
    public static bool IsInsideSendWindow(DateTime utcNow, byte sendDaysMask, TimeOnly windowStart, TimeOnly windowEnd, string timeZoneId)
    {
        var local = ToLocal(utcNow, timeZoneId);
        if ((sendDaysMask & DayBit(local.DayOfWeek)) == 0)
            return false;

        var time = TimeOnly.FromDateTime(local);
        return time >= windowStart && time < windowEnd;
    }

    /// <summary>
    /// The UTC time the next Send_Window opens after <paramref name="utcNow"/>, or <paramref name="utcNow"/>
    /// itself when it is inside the window now. Null when the mask has no day or the timezone is unknown.
    /// A start that falls in a daylight-saving gap moves to the first valid local time after it.
    /// </summary>
    public static DateTime? NextWindowOpeningUtc(DateTime utcNow, byte sendDaysMask, TimeOnly windowStart, TimeOnly windowEnd, string timeZoneId)
    {
        if ((sendDaysMask & 0b1111111) == 0 || !TryGetTimeZone(timeZoneId, out var timeZone))
            return null;
        if (IsInsideSendWindow(utcNow, sendDaysMask, windowStart, windowEnd, timeZoneId))
            return utcNow;

        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), timeZone);
        for (var dayOffset = 0; dayOffset <= 7; dayOffset++)
        {
            var date = localNow.Date.AddDays(dayOffset);
            if ((sendDaysMask & DayBit(date.DayOfWeek)) == 0)
                continue;

            var localStart = DateTime.SpecifyKind(date.Add(windowStart.ToTimeSpan()), DateTimeKind.Unspecified);
            while (timeZone.IsInvalidTime(localStart))
                localStart = localStart.AddMinutes(30);
            if (localStart <= localNow)
                continue;

            return TimeZoneInfo.ConvertTimeToUtc(localStart, timeZone);
        }

        return null;
    }

    /// <summary>
    /// The Effective_Daily_Limit: the lowest of the account Daily_Cap, the campaign EmailDailyLimit
    /// (when set) and the platform ceiling (R14.1, R14.15, R28.14). Never below zero.
    /// </summary>
    public static int EffectiveDailyLimit(int senderDailyCap, int? campaignEmailDailyLimit, int platformMaxDailyCap)
    {
        var limit = Math.Min(senderDailyCap, platformMaxDailyCap);
        if (campaignEmailDailyLimit.HasValue)
            limit = Math.Min(limit, campaignEmailDailyLimit.Value);
        return Math.Max(limit, 0);
    }

    public static bool IsBusinessDay(DateOnly date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    /// <summary>
    /// Adds <paramref name="businessDays"/> Monday to Friday days (no holiday calendar), for the
    /// follow-up due date (R5.5, R14.16) and "no response observed" (R22.9). Zero returns the date.
    /// </summary>
    public static DateOnly AddBusinessDays(DateOnly date, int businessDays)
    {
        if (businessDays < 0)
            throw new ArgumentOutOfRangeException(nameof(businessDays), "Business days cannot be negative.");

        var result = date;
        var remaining = businessDays;
        while (remaining > 0)
        {
            result = result.AddDays(1);
            if (IsBusinessDay(result))
                remaining--;
        }
        return result;
    }

    /// <summary>The first business day after <paramref name="date"/>.</summary>
    public static DateOnly NextBusinessDay(DateOnly date) => AddBusinessDays(date, 1);

    /// <summary>
    /// Exponential backoff: <paramref name="initial"/> for the first retry, doubled on each further
    /// retry (<paramref name="retryNumber"/> starts at 1), limited to <paramref name="cap"/> when set.
    /// </summary>
    public static TimeSpan Backoff(TimeSpan initial, int retryNumber, TimeSpan? cap)
    {
        if (retryNumber < 1)
            throw new ArgumentOutOfRangeException(nameof(retryNumber), "The first retry is number 1.");
        if (initial <= TimeSpan.Zero)
            return TimeSpan.Zero;

        // Doubling 2^30 times already exceeds any sensible wait; clamp to avoid overflow.
        var exponent = Math.Min(retryNumber - 1, 30);
        var seconds = initial.TotalSeconds * Math.Pow(2, exponent);
        var maxSeconds = cap?.TotalSeconds ?? TimeSpan.FromDays(30).TotalSeconds;
        return TimeSpan.FromSeconds(Math.Min(seconds, maxSeconds));
    }

    /// <summary>Default schedule for an unaccepted attempt with no SMTP reply: 30 seconds, doubling, capped at 15 minutes.</summary>
    public static TimeSpan DefaultTransientBackoff(int retryNumber) =>
        Backoff(DefaultTransientInitialBackoff, retryNumber, DefaultTransientBackoffCap);
}
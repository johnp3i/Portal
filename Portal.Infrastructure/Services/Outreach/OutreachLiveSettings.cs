using System.Globalization;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>How the configuration value limits a live setting (R36.3).</summary>
public enum OutreachSettingBound
{
    /// <summary>The stored value may not be above the configuration value.</summary>
    UpperIsConfig,
    /// <summary>The stored value may not be below the configuration value.</summary>
    LowerIsConfig,
    /// <summary>Only the absolute range (and, for maximum spacing, not below the minimum spacing).</summary>
    RangeOnly,
    /// <summary>A list, one item per line.</summary>
    List
}

/// <summary>One live-editable Outreach_Setting (R36.1).</summary>
public record OutreachSettingDefinition(string Key, string Property, string Label, string Help, OutreachSettingBound Bound, int AbsoluteMin, int AbsoluteMax);

/// <summary>
/// The live Outreach_Settings (R36): which OutreachOptions values a Super_Admin can change without
/// a restart, their bounds, how stored [dbo].[PlatformConfig] values merge over the configuration,
/// and the whole-save validation. Pure: no I/O. Keys are "Outreach." plus the property name.
/// Everything else (the dispatcher switch, the founder user, the opt-out base URL and rate limit,
/// poll, parallelism, lease and timeout) stays configuration only (R36.2).
/// </summary>
public static class OutreachLiveSettings
{
    public const string KeyPrefix = "Outreach.";
    public const string PausedKey = "Outreach.IsSendingPaused";
    public const string PausedReasonKey = "Outreach.SendingPausedReason";
    public const string PausedByKey = "Outreach.SendingPausedByUserId";
    public const string PausedAtKey = "Outreach.SendingPausedAtUtc";
    public const string ResumedReasonKey = "Outreach.SendingResumedReason";
    public const string ResumedByKey = "Outreach.SendingResumedByUserId";
    public const string ResumedAtKey = "Outreach.SendingResumedAtUtc";
    public const int MaxListItems = 200;
    public const int MaxListItemLength = 100;

    public static readonly IReadOnlyList<OutreachSettingDefinition> Definitions = new[]
    {
        Int(nameof(OutreachOptions.MaxDailyCap), "Daily cap ceiling", "Highest daily cap a sender or campaign can have.", OutreachSettingBound.UpperIsConfig, 1, 1000),
        Int(nameof(OutreachOptions.MaxActiveAccountsPerBusiness), "Active senders per business", "Active and pending sender accounts a business can have.", OutreachSettingBound.UpperIsConfig, 1, 100),
        Int(nameof(OutreachOptions.MinSpacingSeconds), "Minimum spacing (seconds)", "Shortest wait between two emails of one sender.", OutreachSettingBound.LowerIsConfig, 1, 86400),
        Int(nameof(OutreachOptions.MaxSpacingSeconds), "Maximum spacing (seconds)", "Longest wait between two emails of one sender.", OutreachSettingBound.RangeOnly, 1, 86400),
        Int(nameof(OutreachOptions.MaxSmtpAttempts), "Max SMTP attempts", "Attempts for a failure the server demonstrably did not accept.", OutreachSettingBound.UpperIsConfig, 1, 5),
        Int(nameof(OutreachOptions.FailureThreshold), "Failures before a sender pauses", "Consecutive failures that pause a sender automatically.", OutreachSettingBound.UpperIsConfig, 1, 100),
        Int(nameof(OutreachOptions.MaxFollowUpDelayBusinessDays), "Follow-up delay ceiling (business days)", "Longest follow-up delay a campaign can set.", OutreachSettingBound.UpperIsConfig, 1, 365),
        Int(nameof(OutreachOptions.UncontactedRetentionDays), "Keep uncontacted prospects (days)", "Used by the retention job (phase C).", OutreachSettingBound.UpperIsConfig, 1, 3650),
        Int(nameof(OutreachOptions.ContactedRetentionDays), "Keep contacted prospects (days)", "Used by the retention job (phase C).", OutreachSettingBound.UpperIsConfig, 1, 3650),
        List(nameof(OutreachOptions.FreeMailDomains), "Free webmail domains", "One domain per line. Addresses on these domains are never emailed."),
        List(nameof(OutreachOptions.RoleBasedLocalParts), "Role-based address names", "One per line, the part before @ (info, sales, hello ...)."),
        List(nameof(OutreachOptions.EligibleLegalStatuses), "Eligible legal statuses", "One per line. Add a status only after legal confirmation.")
    };

    public static OutreachSettingDefinition? Find(string key) =>
        Definitions.FirstOrDefault(definition => string.Equals(definition.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The configuration value of a setting as text (lists one item per line, with the built-in defaults when empty).</summary>
    public static string ConfigText(OutreachOptions config, OutreachSettingDefinition definition) => ValueText(config, definition);

    /// <summary>The value of a setting in <paramref name="options"/> as text.</summary>
    public static string ValueText(OutreachOptions options, OutreachSettingDefinition definition) => definition.Property switch
    {
        nameof(OutreachOptions.FreeMailDomains) => string.Join("\n", options.GetFreeMailDomains()),
        nameof(OutreachOptions.RoleBasedLocalParts) => string.Join("\n", options.GetRoleBasedLocalParts()),
        nameof(OutreachOptions.EligibleLegalStatuses) => string.Join("\n", options.GetEligibleLegalStatuses()),
        _ => GetInt(options, definition.Property).ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>Text for the page, for example "1 to 10 (configuration upper bound)".</summary>
    public static string Describe(OutreachOptions config, OutreachSettingDefinition definition) => definition.Bound switch
    {
        OutreachSettingBound.UpperIsConfig => $"{definition.AbsoluteMin} to {GetInt(config, definition.Property)} (configuration upper bound)",
        OutreachSettingBound.LowerIsConfig => $"at least {GetInt(config, definition.Property)} (configuration lower bound)",
        OutreachSettingBound.RangeOnly => $"{definition.AbsoluteMin} to {definition.AbsoluteMax}, not below the minimum spacing",
        _ => $"up to {MaxListItems} lines"
    };

    /// <summary>
    /// The effective options: the configuration overridden by every valid stored value. A stored value
    /// that cannot be parsed or is past its bound is ignored (the configuration value is used) and
    /// reported in <paramref name="problems"/> (R36.6). The Platform_Pause is read from its own key.
    /// </summary>
    public static OutreachOptions Merge(OutreachOptions config, IReadOnlyDictionary<string, string> stored, List<string> problems)
    {
        var effective = config.Clone();
        foreach (var definition in Definitions)
        {
            if (!TryGet(stored, definition.Key, out var text))
                continue;
            var error = Apply(effective, config, definition, text);
            if (error != null)
                problems.Add($"Stored setting {definition.Key} ignored: {error}");
        }

        // A stored spacing pair that crosses falls back to the configuration for both.
        if (effective.MinSpacingSeconds > effective.MaxSpacingSeconds)
        {
            problems.Add("Stored spacing ignored: the minimum spacing was greater than the maximum.");
            effective.MinSpacingSeconds = config.MinSpacingSeconds;
            effective.MaxSpacingSeconds = config.MaxSpacingSeconds;
        }

        effective.IsSendingPaused = TryGet(stored, PausedKey, out var paused)
            && string.Equals(paused.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        return effective;
    }

    /// <summary>
    /// Validates a whole save (R36.3). Returns every error, naming the field; when there are none,
    /// <paramref name="normalized"/> holds the values to store, keyed by setting key.
    /// </summary>
    public static List<string> ValidateSave(OutreachOptions config, IReadOnlyDictionary<string, string?> posted,
        out Dictionary<string, string> normalized)
    {
        var errors = new List<string>();
        normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var merged = config.Clone();

        foreach (var definition in Definitions)
        {
            if (!posted.TryGetValue(definition.Key, out var text) || text == null)
                continue;
            var error = Apply(merged, config, definition, text);
            if (error != null)
                errors.Add($"{definition.Label}: {error}");
            else
                normalized[definition.Key] = ValueText(merged, definition);
        }

        if (errors.Count == 0 && merged.MinSpacingSeconds > merged.MaxSpacingSeconds)
            errors.Add("Maximum spacing (seconds): must not be below the minimum spacing.");
        if (errors.Count == 0)
            errors.AddRange(merged.Validate());

        if (errors.Count > 0)
            normalized.Clear();
        return errors;
    }

    /// <summary>Parses and applies one value; returns the error, or null when it was applied.</summary>
    private static string? Apply(OutreachOptions target, OutreachOptions config, OutreachSettingDefinition definition, string text)
    {
        if (definition.Bound == OutreachSettingBound.List)
        {
            var items = (text ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Where(item => item.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (items.Length == 0)
                return "enter at least one line";
            if (items.Length > MaxListItems)
                return $"at most {MaxListItems} lines";
            if (items.Any(item => item.Length > MaxListItemLength || item.Contains(' ') && definition.Property != nameof(OutreachOptions.EligibleLegalStatuses)))
                return $"each line must be one value of at most {MaxListItemLength} characters";

            switch (definition.Property)
            {
                case nameof(OutreachOptions.FreeMailDomains): target.FreeMailDomains = items; break;
                case nameof(OutreachOptions.RoleBasedLocalParts): target.RoleBasedLocalParts = items; break;
                case nameof(OutreachOptions.EligibleLegalStatuses): target.EligibleLegalStatuses = items; break;
            }
            return null;
        }

        if (!int.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return "must be a whole number";
        if (value < definition.AbsoluteMin || value > definition.AbsoluteMax)
            return $"must be between {definition.AbsoluteMin} and {definition.AbsoluteMax}";

        var configValue = GetInt(config, definition.Property);
        if (definition.Bound == OutreachSettingBound.UpperIsConfig && value > configValue)
            return $"must not be above {configValue}, the value in the configuration file";
        if (definition.Bound == OutreachSettingBound.LowerIsConfig && value < configValue)
            return $"must not be below {configValue}, the value in the configuration file";

        SetInt(target, definition.Property, value);
        return null;
    }

    private static bool TryGet(IReadOnlyDictionary<string, string> stored, string key, out string value)
    {
        foreach (var pair in stored)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static int GetInt(OutreachOptions options, string property) => property switch
    {
        nameof(OutreachOptions.MaxDailyCap) => options.MaxDailyCap,
        nameof(OutreachOptions.MaxActiveAccountsPerBusiness) => options.MaxActiveAccountsPerBusiness,
        nameof(OutreachOptions.MinSpacingSeconds) => options.MinSpacingSeconds,
        nameof(OutreachOptions.MaxSpacingSeconds) => options.MaxSpacingSeconds,
        nameof(OutreachOptions.MaxSmtpAttempts) => options.MaxSmtpAttempts,
        nameof(OutreachOptions.FailureThreshold) => options.FailureThreshold,
        nameof(OutreachOptions.MaxFollowUpDelayBusinessDays) => options.MaxFollowUpDelayBusinessDays,
        nameof(OutreachOptions.UncontactedRetentionDays) => options.UncontactedRetentionDays,
        nameof(OutreachOptions.ContactedRetentionDays) => options.ContactedRetentionDays,
        _ => throw new ArgumentOutOfRangeException(nameof(property), property, "Not an integer setting.")
    };

    private static void SetInt(OutreachOptions options, string property, int value)
    {
        switch (property)
        {
            case nameof(OutreachOptions.MaxDailyCap): options.MaxDailyCap = value; break;
            case nameof(OutreachOptions.MaxActiveAccountsPerBusiness): options.MaxActiveAccountsPerBusiness = value; break;
            case nameof(OutreachOptions.MinSpacingSeconds): options.MinSpacingSeconds = value; break;
            case nameof(OutreachOptions.MaxSpacingSeconds): options.MaxSpacingSeconds = value; break;
            case nameof(OutreachOptions.MaxSmtpAttempts): options.MaxSmtpAttempts = value; break;
            case nameof(OutreachOptions.FailureThreshold): options.FailureThreshold = value; break;
            case nameof(OutreachOptions.MaxFollowUpDelayBusinessDays): options.MaxFollowUpDelayBusinessDays = value; break;
            case nameof(OutreachOptions.UncontactedRetentionDays): options.UncontactedRetentionDays = value; break;
            case nameof(OutreachOptions.ContactedRetentionDays): options.ContactedRetentionDays = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(property), property, "Not an integer setting.");
        }
    }

    private static OutreachSettingDefinition Int(string property, string label, string help, OutreachSettingBound bound, int min, int max) =>
        new(KeyPrefix + property, property, label, help, bound, min, max);

    private static OutreachSettingDefinition List(string property, string label, string help) =>
        new(KeyPrefix + property, property, label, help, OutreachSettingBound.List, 0, 0);
}

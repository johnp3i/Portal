using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 14.5 / 14.6 (R36.3, R36.6, R36.7): how stored live settings merge over the configuration,
/// the safe bounds (upper bound, lower bound for the minimum spacing), the whole-save validation
/// and the Platform_Pause key. Pure: no database.
/// </summary>
public class OutreachLiveSettingsTests
{
    private static OutreachOptions Config() => new()
    {
        MaxDailyCap = 10,
        MaxActiveAccountsPerBusiness = 3,
        MinSpacingSeconds = 120,
        MaxSpacingSeconds = 420,
        MaxSmtpAttempts = 3,
        FailureThreshold = 3,
        MaxFollowUpDelayBusinessDays = 30,
        UncontactedRetentionDays = 180,
        ContactedRetentionDays = 365
    };

    private static Dictionary<string, string> Stored(params (string Key, string Value)[] values) =>
        values.ToDictionary(value => value.Key, value => value.Value, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, string?> Posted(params (string Key, string? Value)[] values) =>
        values.ToDictionary(value => value.Key, value => value.Value, StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ merge (read side)

    [Fact]
    public void Merge_WithNothingStored_UsesTheConfiguration_AndIsNotPaused()
    {
        var problems = new List<string>();
        var effective = OutreachLiveSettings.Merge(Config(), Stored(), problems);

        Assert.Empty(problems);
        Assert.Equal(10, effective.MaxDailyCap);
        Assert.Equal(120, effective.MinSpacingSeconds);
        Assert.False(effective.IsSendingPaused);
    }

    [Fact]
    public void Merge_ValidStoredValues_OverrideTheConfiguration_CaseInsensitiveKeys()
    {
        var problems = new List<string>();
        var effective = OutreachLiveSettings.Merge(Config(), Stored(
            ("outreach.maxdailycap", "8"),
            ("Outreach.MinSpacingSeconds", "180"),
            ("Outreach.FreeMailDomains", "gmail.com\nexample-webmail.com")), problems);

        Assert.Empty(problems);
        Assert.Equal(8, effective.MaxDailyCap);
        Assert.Equal(180, effective.MinSpacingSeconds);
        Assert.Equal(new[] { "gmail.com", "example-webmail.com" }, effective.GetFreeMailDomains());
    }

    [Theory]
    [InlineData("Outreach.MaxDailyCap", "11")]          // above the configuration upper bound
    [InlineData("Outreach.MaxSmtpAttempts", "6")]       // above the absolute range
    [InlineData("Outreach.MinSpacingSeconds", "60")]    // below the configuration lower bound
    [InlineData("Outreach.FailureThreshold", "three")]  // not a number
    [InlineData("Outreach.EligibleLegalStatuses", " ")] // an empty list
    public void Merge_InvalidStoredValue_IsIgnored_AndReported(string key, string value)
    {
        var config = Config();
        var problems = new List<string>();
        var effective = OutreachLiveSettings.Merge(config, Stored((key, value)), problems);

        var problem = Assert.Single(problems);
        Assert.Contains(key, problem);
        Assert.Equal(config.MaxDailyCap, effective.MaxDailyCap);
        Assert.Equal(config.MaxSmtpAttempts, effective.MaxSmtpAttempts);
        Assert.Equal(config.MinSpacingSeconds, effective.MinSpacingSeconds);
        Assert.Equal(config.FailureThreshold, effective.FailureThreshold);
        Assert.Equal(config.GetEligibleLegalStatuses(), effective.GetEligibleLegalStatuses());
    }

    [Fact]
    public void Merge_StoredSpacingThatCrosses_FallsBackToTheConfigurationForBoth()
    {
        var problems = new List<string>();
        var effective = OutreachLiveSettings.Merge(Config(), Stored(
            ("Outreach.MinSpacingSeconds", "500"),
            ("Outreach.MaxSpacingSeconds", "300")), problems);

        Assert.Single(problems);
        Assert.Equal(120, effective.MinSpacingSeconds);
        Assert.Equal(420, effective.MaxSpacingSeconds);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    [InlineData("yes", false)]
    [InlineData("", false)]
    public void Merge_PauseKey_OnlyTrueMeansPaused(string value, bool expected)
    {
        var effective = OutreachLiveSettings.Merge(Config(), Stored((OutreachLiveSettings.PausedKey, value)), new List<string>());
        Assert.Equal(expected, effective.IsSendingPaused);
    }

    [Fact]
    public void Merge_AConfigurationFilePause_HasNoEffect()
    {
        var config = Config();
        config.IsSendingPaused = true;
        Assert.False(OutreachLiveSettings.Merge(config, Stored(), new List<string>()).IsSendingPaused);
    }

    [Fact]
    public void Merge_DoesNotChangeTheConfigurationObject()
    {
        var config = Config();
        OutreachLiveSettings.Merge(config, Stored(("Outreach.MaxDailyCap", "5"), ("Outreach.FreeMailDomains", "a.example")), new List<string>());

        Assert.Equal(10, config.MaxDailyCap);
        Assert.Empty(config.FreeMailDomains);
    }

    // ------------------------------------------------------------------ whole-save validation (write side)

    [Fact]
    public void ValidateSave_ValuesInsideTheBounds_AreNormalized()
    {
        var errors = OutreachLiveSettings.ValidateSave(Config(), Posted(
            ("Outreach.MaxDailyCap", " 8 "),
            ("Outreach.MinSpacingSeconds", "120"),
            ("Outreach.RoleBasedLocalParts", "Info\r\nsales\n\nINFO\n")), out var normalized);

        Assert.Empty(errors);
        Assert.Equal("8", normalized["Outreach.MaxDailyCap"]);
        Assert.Equal("120", normalized["Outreach.MinSpacingSeconds"]);
        Assert.Equal("info\nsales", normalized["Outreach.RoleBasedLocalParts"]);
    }

    [Fact]
    public void ValidateSave_ValuesPastTheirSafeBound_RejectTheWholeSave_NamingEveryField()
    {
        var errors = OutreachLiveSettings.ValidateSave(Config(), Posted(
            ("Outreach.MaxDailyCap", "8"),                     // valid, but still not stored
            ("Outreach.MaxActiveAccountsPerBusiness", "4"),    // above the upper bound 3
            ("Outreach.MinSpacingSeconds", "119"),             // below the lower bound 120
            ("Outreach.ContactedRetentionDays", "abc")), out var normalized);

        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, error => error.StartsWith("Active senders per business"));
        Assert.Contains(errors, error => error.StartsWith("Minimum spacing (seconds)"));
        Assert.Contains(errors, error => error.StartsWith("Keep contacted prospects (days)"));
        Assert.Empty(normalized);
    }

    [Fact]
    public void ValidateSave_MinimumSpacingAboveMaximum_IsRejected()
    {
        var errors = OutreachLiveSettings.ValidateSave(Config(), Posted(
            ("Outreach.MinSpacingSeconds", "600"),
            ("Outreach.MaxSpacingSeconds", "500")), out var normalized);

        var error = Assert.Single(errors);
        Assert.Contains("Maximum spacing", error);
        Assert.Empty(normalized);
    }

    [Fact]
    public void ValidateSave_TheConfigurationValueItself_IsAllowed()
    {
        var config = Config();
        var posted = Posted(OutreachLiveSettings.Definitions
            .Select(definition => (definition.Key, (string?)OutreachLiveSettings.ConfigText(config, definition)))
            .ToArray());

        Assert.Empty(OutreachLiveSettings.ValidateSave(config, posted, out var normalized));
        Assert.Equal(OutreachLiveSettings.Definitions.Count, normalized.Count);
    }

    [Theory]
    [InlineData("Outreach.FreeMailDomains", "gmail.com\nnot a domain")]
    [InlineData("Outreach.RoleBasedLocalParts", "")]
    public void ValidateSave_InvalidLists_AreRejected(string key, string value)
    {
        var errors = OutreachLiveSettings.ValidateSave(Config(), Posted((key, value)), out _);
        Assert.Single(errors);
    }

    [Fact]
    public void ValidateSave_LegalStatusesMayContainSpaces()
    {
        Assert.Empty(OutreachLiveSettings.ValidateSave(Config(), Posted(("Outreach.EligibleLegalStatuses", "limited company\nLLP")), out _));
    }

    [Fact]
    public void ValidateSave_KeysNotPosted_AreLeftOut()
    {
        Assert.Empty(OutreachLiveSettings.ValidateSave(Config(), Posted(("Outreach.MaxDailyCap", "9")), out var normalized));
        Assert.Equal(new[] { "Outreach.MaxDailyCap" }, normalized.Keys);
    }

    // ------------------------------------------------------------------ page text and audit text

    [Fact]
    public void Describe_NamesTheBoundOfEachKind()
    {
        var config = Config();
        Assert.Equal("1 to 10 (configuration upper bound)", OutreachLiveSettings.Describe(config, OutreachLiveSettings.Find("Outreach.MaxDailyCap")!));
        Assert.Equal("at least 120 (configuration lower bound)", OutreachLiveSettings.Describe(config, OutreachLiveSettings.Find("Outreach.MinSpacingSeconds")!));
    }

    [Fact]
    public void ChangeDetail_NumbersShowPreviousAndNew_ListsShowAddedAndRemoved()
    {
        var cap = OutreachLiveSettings.Find("Outreach.MaxDailyCap")!;
        Assert.Equal("Daily cap ceiling (Outreach.MaxDailyCap): 10 -> 8", OutreachSettingsService.ChangeDetail(cap, "10", "8"));

        var domains = OutreachLiveSettings.Find("Outreach.FreeMailDomains")!;
        Assert.Equal("Free webmail domains (Outreach.FreeMailDomains): added c.example; removed a.example",
            OutreachSettingsService.ChangeDetail(domains, "a.example\nb.example", "b.example\nc.example"));
    }

    [Fact]
    public void ReadPause_ReadsTheStoredState()
    {
        var at = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
        var state = OutreachSettingsService.ReadPause(Stored(
            (OutreachLiveSettings.PausedKey, "true"),
            (OutreachLiveSettings.PausedReasonKey, "Provider block"),
            (OutreachLiveSettings.PausedByKey, "user-1"),
            (OutreachLiveSettings.PausedAtKey, at.ToString("o"))));

        Assert.True(state.IsPaused);
        Assert.Equal("Provider block", state.PausedReason);
        Assert.Equal("user-1", state.PausedByUserId);
        Assert.Equal(at, state.PausedAtUtc);
    }
}

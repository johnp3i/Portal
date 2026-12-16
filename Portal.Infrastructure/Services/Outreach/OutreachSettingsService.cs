using System.Globalization;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// The live settings cache (R36.5), implemented in the web project by OutreachSettingsProvider.
/// <see cref="Configuration"/> is the configuration file value of every setting: the default and
/// the safe bound. <see cref="RefreshAsync"/> reloads at once after a save or a pause change.
/// </summary>
public interface IOutreachSettingsCache
{
    OutreachOptions Configuration { get; }

    Task RefreshAsync();
}

/// <summary>One editable setting as the page shows it.</summary>
public record OutreachSettingRow(OutreachSettingDefinition Definition, string Value, string ConfigValue, string Bounds, bool IsStored);

/// <summary>A configuration-only setting, shown read-only (R36.2).</summary>
public record OutreachReadOnlySetting(string Name, string Value);

/// <summary>The Platform_Pause and its last change (R36.7, R36.8).</summary>
public record OutreachPauseState
{
    public bool IsPaused { get; init; }
    public string? PausedReason { get; init; }
    public string? PausedByUserId { get; init; }
    public DateTime? PausedAtUtc { get; init; }
    public string? ResumedReason { get; init; }
    public string? ResumedByUserId { get; init; }
    public DateTime? ResumedAtUtc { get; init; }
}

/// <summary>Everything the settings section of the administration page shows.</summary>
public record OutreachSettingsPage
{
    public List<OutreachSettingRow> Rows { get; init; } = new();
    public List<OutreachReadOnlySetting> ReadOnly { get; init; } = new();
    public OutreachPauseState Pause { get; init; } = new();

    /// <summary>Stored values that are ignored because they cannot be read or are past their bound (R36.6).</summary>
    public List<string> Problems { get; init; } = new();

    public bool IsDispatcherEnabled { get; init; }
}

/// <summary>Outcome of a save: every error names its field (R36.3).</summary>
public record OutreachSettingsSaveResult(bool Success, int ChangedCount, List<string> Errors);

/// <summary>
/// Live Outreach_Settings and the Platform_Pause (R36). Values live in [dbo].[PlatformConfig]
/// under "Outreach." keys; a missing key uses the configuration value. A save is validated as a
/// whole: one invalid field rejects everything and nothing is stored (R36.3). Each changed value
/// gets one audit entry (platform-wide, BusinessId NULL) with the previous and the new value
/// (R36.4). Only a Super_Admin may change anything; the controller checks the role as well.
/// </summary>
public class OutreachSettingsService
{
    public const string AuditEntityType = "OutreachSettings";
    public const string AuditSettingChanged = "SettingChanged";
    public const string AuditSendingPaused = "SendingPaused";
    public const string AuditSendingResumed = "SendingResumed";
    public const int MaxReasonLength = 500;

    private const string NotAllowed = "Only a Super Admin can change the outreach settings.";

    private readonly PlatformConfigRepository _configRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly OutreachTransaction _transaction;
    private readonly IOutreachSettingsCache _cache;

    public OutreachSettingsService(
        PlatformConfigRepository configRepository,
        AuditEntryRepository auditRepository,
        OutreachTransaction transaction,
        IOutreachSettingsCache cache)
    {
        _configRepository = configRepository;
        _auditRepository = auditRepository;
        _transaction = transaction;
        _cache = cache;
    }

    /// <summary>The settings as stored now (read fresh, not from the cache).</summary>
    public async Task<OutreachSettingsPage> GetPageAsync()
    {
        try
        {
            var config = _cache.Configuration;
            var stored = await ReadStoredAsync();
            var problems = new List<string>();
            var effective = OutreachLiveSettings.Merge(config, stored, problems);

            var rows = OutreachLiveSettings.Definitions
                .Select(definition => new OutreachSettingRow(
                    definition,
                    OutreachLiveSettings.ValueText(effective, definition),
                    OutreachLiveSettings.ConfigText(config, definition),
                    OutreachLiveSettings.Describe(config, definition),
                    stored.ContainsKey(definition.Key)))
                .ToList();

            return new OutreachSettingsPage
            {
                Rows = rows,
                ReadOnly = ReadOnlySettings(config),
                Pause = ReadPause(stored),
                Problems = problems,
                IsDispatcherEnabled = config.EnableDispatcher
            };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Validates the posted values as a whole and stores the changed ones, with one audit entry each.
    /// Keys that are not posted are left as they are.
    /// </summary>
    public async Task<OutreachSettingsSaveResult> SaveAsync(IReadOnlyDictionary<string, string?> posted, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return new OutreachSettingsSaveResult(false, 0, new List<string> { NotAllowed });

            var config = _cache.Configuration;
            var errors = OutreachLiveSettings.ValidateSave(config, posted, out var normalized);
            if (errors.Count > 0)
                return new OutreachSettingsSaveResult(false, 0, errors);

            var stored = await ReadStoredAsync();
            var effective = OutreachLiveSettings.Merge(config, stored, new List<string>());

            var changes = new List<(OutreachSettingDefinition Definition, string Previous, string Value)>();
            foreach (var definition in OutreachLiveSettings.Definitions)
            {
                if (!normalized.TryGetValue(definition.Key, out var value))
                    continue;

                var previous = OutreachLiveSettings.ValueText(effective, definition);
                var isStored = stored.TryGetValue(definition.Key, out var raw);

                // A value equal to the one in use is not written, unless the stored text differs
                // (for example an invalid stored value that was being ignored).
                if (value == previous && (!isStored || raw == value))
                    continue;
                changes.Add((definition, previous, value));
            }

            if (changes.Count == 0)
                return new OutreachSettingsSaveResult(true, 0, new List<string>());

            await _transaction.RunAsync(async () =>
            {
                foreach (var change in changes)
                {
                    await _configRepository.UpsertAsync(change.Definition.Key, change.Value);
                    await AuditAsync(AuditSettingChanged, actorUserId, ChangeDetail(change.Definition, change.Previous, change.Value));
                }
            });

            await _cache.RefreshAsync();
            return new OutreachSettingsSaveResult(true, changes.Count, new List<string>());
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Switches the Platform_Pause on (R36.7): nothing is cancelled, queued email waits.</summary>
    public async Task<ServiceResult> PauseAsync(string? reason, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail(NotAllowed);
            var text = (reason ?? string.Empty).Trim();
            if (text.Length is < 1 or > MaxReasonLength)
                return ServiceResult.Fail($"Enter a reason of 1 to {MaxReasonLength} characters.");

            var stored = await ReadStoredAsync();
            if (ReadPause(stored).IsPaused)
                return ServiceResult.Fail("All outreach sending is already paused.");

            var now = Utc(DateTime.UtcNow);
            await _transaction.RunAsync(async () =>
            {
                await _configRepository.UpsertAsync(OutreachLiveSettings.PausedReasonKey, text);
                await _configRepository.UpsertAsync(OutreachLiveSettings.PausedByKey, actorUserId);
                await _configRepository.UpsertAsync(OutreachLiveSettings.PausedAtKey, now);
                await _configRepository.UpsertAsync(OutreachLiveSettings.PausedKey, "true");
                await AuditAsync(AuditSendingPaused, actorUserId, "All outreach sending paused. Reason: " + text);
            });

            await _cache.RefreshAsync();
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Switches the Platform_Pause off (R36.8): the dispatcher resumes from its next cycle.</summary>
    public async Task<ServiceResult> ResumeAsync(string? reason, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail(NotAllowed);
            var text = (reason ?? string.Empty).Trim();
            if (text.Length is < 1 or > MaxReasonLength)
                return ServiceResult.Fail($"Enter a reason of 1 to {MaxReasonLength} characters.");

            var stored = await ReadStoredAsync();
            if (!ReadPause(stored).IsPaused)
                return ServiceResult.Fail("Outreach sending is not paused.");

            var now = Utc(DateTime.UtcNow);
            await _transaction.RunAsync(async () =>
            {
                await _configRepository.UpsertAsync(OutreachLiveSettings.ResumedReasonKey, text);
                await _configRepository.UpsertAsync(OutreachLiveSettings.ResumedByKey, actorUserId);
                await _configRepository.UpsertAsync(OutreachLiveSettings.ResumedAtKey, now);
                await _configRepository.UpsertAsync(OutreachLiveSettings.PausedKey, "false");
                await AuditAsync(AuditSendingResumed, actorUserId, "Outreach sending resumed. Reason: " + text);
            });

            await _cache.RefreshAsync();
            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task<Dictionary<string, string>> ReadStoredAsync()
    {
        var stored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in await _configRepository.GetByPrefixAsync(OutreachLiveSettings.KeyPrefix))
            stored.TryAdd(record.Key, record.Value ?? string.Empty);
        return stored;
    }

    /// <summary>The pause state from the stored keys; anything but "true" means not paused.</summary>
    public static OutreachPauseState ReadPause(IReadOnlyDictionary<string, string> stored)
    {
        string? Get(string key) => stored.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

        return new OutreachPauseState
        {
            IsPaused = string.Equals(Get(OutreachLiveSettings.PausedKey), "true", StringComparison.OrdinalIgnoreCase),
            PausedReason = Get(OutreachLiveSettings.PausedReasonKey),
            PausedByUserId = Get(OutreachLiveSettings.PausedByKey),
            PausedAtUtc = ParseUtc(Get(OutreachLiveSettings.PausedAtKey)),
            ResumedReason = Get(OutreachLiveSettings.ResumedReasonKey),
            ResumedByUserId = Get(OutreachLiveSettings.ResumedByKey),
            ResumedAtUtc = ParseUtc(Get(OutreachLiveSettings.ResumedAtKey))
        };
    }

    /// <summary>The configuration-only settings (R36.2). Holds no secrets.</summary>
    public static List<OutreachReadOnlySetting> ReadOnlySettings(OutreachOptions config) => new()
    {
        new("Dispatcher switch (EnableDispatcher)", config.EnableDispatcher ? "On" : "Off"),
        new("Founder user (FounderUserId)", string.IsNullOrWhiteSpace(config.FounderUserId) ? "Not set (Super Admin only)" : "Set"),
        new("Opt-out base URL", config.OptOutBaseUrl),
        new("Opt-out rate limit (per minute)", config.OptOutRateLimitPerMinute.ToString(CultureInfo.InvariantCulture)),
        new("Invalid opt-out link contact (OptOutContactEmail)", string.IsNullOrWhiteSpace(config.OptOutContactEmail) ? "Not set" : config.OptOutContactEmail),
        new("Poll interval (seconds)", config.PollIntervalSeconds.ToString(CultureInfo.InvariantCulture)),
        new("Parallel sender accounts", config.MaxParallelAccounts.ToString(CultureInfo.InvariantCulture)),
        new("Lease length (seconds)", config.LeaseSeconds.ToString(CultureInfo.InvariantCulture)),
        new("Connection timeout (seconds)", config.SenderConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture))
    };

    /// <summary>Audit text: numbers as previous and new value, lists as the lines added and removed.</summary>
    public static string ChangeDetail(OutreachSettingDefinition definition, string previous, string value)
    {
        if (definition.Bound != OutreachSettingBound.List)
            return $"{definition.Label} ({definition.Key}): {previous} -> {value}";

        static HashSet<string> Lines(string text) => new(
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).Where(line => line.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var before = Lines(previous);
        var after = Lines(value);
        var added = after.Where(line => !before.Contains(line)).ToList();
        var removed = before.Where(line => !after.Contains(line)).ToList();
        var parts = new List<string>();
        if (added.Count > 0) parts.Add("added " + string.Join(", ", added));
        if (removed.Count > 0) parts.Add("removed " + string.Join(", ", removed));
        if (parts.Count == 0) parts.Add("stored the list in use");
        return $"{definition.Label} ({definition.Key}): {string.Join("; ", parts)}";
    }

    private Task<int> AuditAsync(string actionType, string actorUserId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = null,
            EntityType = AuditEntityType,
            EntityId = null,
            ActionType = actionType,
            ActedByUserId = string.IsNullOrEmpty(actorUserId) ? null : actorUserId,
            Detail = detail
        });

    private static string Utc(DateTime value) => value.ToString("o", CultureInfo.InvariantCulture);

    private static DateTime? ParseUtc(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed.ToUniversalTime() : null;
}

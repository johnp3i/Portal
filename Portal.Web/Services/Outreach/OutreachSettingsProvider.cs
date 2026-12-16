using Microsoft.Extensions.Options;
using Portal.Infrastructure.Repositories;
using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.Services.Outreach;

/// <summary>
/// Holds the options of one DI scope when they must not change inside it: the dispatcher sets the
/// cycle's snapshot here before it resolves anything, so every account of a cycle uses the same
/// settings (R36.5). Null in a normal request scope, which then uses the provider's current value.
/// </summary>
public class OutreachOptionsSnapshot
{
    public OutreachOptions? Options { get; set; }
}

/// <summary>
/// The live Outreach_Settings (R36.5, R36.6): the configuration file values overridden by the valid
/// "Outreach." keys of [dbo].[PlatformConfig], cached for at most 60 seconds.
///
/// The dispatcher calls <see cref="GetAsync"/> once per cycle, which reloads when the cache has
/// expired. Requests use <see cref="Current"/>: the first use waits for the load, later ones get the
/// cached value and start a reload in the background when it has expired, so a request never waits
/// on the database for settings. A save calls <see cref="RefreshAsync"/> and is visible at once.
///
/// A stored value that is invalid is ignored (the configuration value is used) and raises one alert
/// per distinct problem set. When the table cannot be read, the last good settings stay in use (the
/// configuration values before the first successful read), an alert is raised and the read is
/// retried after 15 seconds. Sending never stops for that reason alone.
/// </summary>
public sealed class OutreachSettingsProvider : IOutreachSettingsCache
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(15);

    private readonly OutreachOptions _configuration;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutreachSettingsProvider> _logger;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private sealed record Snapshot(OutreachOptions Options, DateTime ExpiresUtc);

    private volatile Snapshot? _snapshot;
    private int _isBackgroundRefreshRunning;
    private string? _lastProblemText;

    public OutreachSettingsProvider(
        IOptions<OutreachOptions> configuration,
        IServiceScopeFactory scopeFactory,
        ILogger<OutreachSettingsProvider> logger)
    {
        _configuration = configuration.Value;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>The configuration file values: the defaults and the safe bounds.</summary>
    public OutreachOptions Configuration => _configuration;

    /// <summary>The effective settings for a request. Treat the returned object as read-only.</summary>
    public OutreachOptions Current
    {
        get
        {
            var snapshot = _snapshot;
            if (snapshot == null)
                return Task.Run(() => GetAsync()).GetAwaiter().GetResult();

            if (DateTime.UtcNow >= snapshot.ExpiresUtc && Interlocked.CompareExchange(ref _isBackgroundRefreshRunning, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await GetAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Outreach settings: background refresh failed.");
                    }
                    finally
                    {
                        Volatile.Write(ref _isBackgroundRefreshRunning, 0);
                    }
                });
            }

            return snapshot.Options;
        }
    }

    /// <summary>The effective settings, reloaded first when the cache has expired.</summary>
    public async Task<OutreachOptions> GetAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _snapshot;
        if (snapshot != null && DateTime.UtcNow < snapshot.ExpiresUtc)
            return snapshot.Options;

        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            snapshot = _snapshot;
            if (snapshot != null && DateTime.UtcNow < snapshot.ExpiresUtc)
                return snapshot.Options;
            return await LoadAsync();
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>Reloads now, whatever the age of the cache.</summary>
    public async Task RefreshAsync()
    {
        await _loadLock.WaitAsync();
        try
        {
            await LoadAsync();
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>Reads and merges the stored values. Called under the load lock only.</summary>
    private async Task<OutreachOptions> LoadAsync()
    {
        try
        {
            var stored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var scope = _scopeFactory.CreateScope())
            {
                // Only the repository is resolved here: resolving OutreachOptions in this scope would
                // ask this provider again.
                var repository = scope.ServiceProvider.GetRequiredService<PlatformConfigRepository>();
                foreach (var record in await repository.GetByPrefixAsync(OutreachLiveSettings.KeyPrefix))
                    stored.TryAdd(record.Key, record.Value ?? string.Empty);
            }

            var problems = new List<string>();
            var effective = OutreachLiveSettings.Merge(_configuration, stored, problems);
            _snapshot = new Snapshot(effective, DateTime.UtcNow.Add(CacheDuration));

            var problemText = problems.Count == 0 ? null : string.Join(" ", problems);
            if (problemText != null && problemText != _lastProblemText)
                await RaiseAlertAsync("outreach-settings-invalid",
                    "Some stored outreach settings are invalid and are ignored; the configuration values are used instead. " + problemText);
            _lastProblemText = problemText;

            return effective;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Outreach settings could not be read; the last good settings stay in use.");
            var fallback = _snapshot?.Options ?? _configuration.Clone();
            _snapshot = new Snapshot(fallback, DateTime.UtcNow.Add(RetryAfterFailure));
            await RaiseAlertAsync("outreach-settings-unreadable",
                "The outreach settings could not be read from PlatformConfig. The last good settings (or the configuration values) are used; sending continues.");
            return fallback;
        }
    }

    private async Task RaiseAlertAsync(string key, string message)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IOutreachAdminAlert>().RaiseAsync(key, message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Outreach settings: alert {Key} could not be raised.", key);
        }
    }
}

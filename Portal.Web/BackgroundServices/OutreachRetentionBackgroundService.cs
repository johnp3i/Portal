using Portal.Infrastructure.Services.Outreach;

namespace Portal.Web.BackgroundServices;

/// <summary>
/// The daily outreach retention job (R26.1, phase C). Runs once a day at a configurable UTC time
/// (OutreachRetention:ScheduledTimeUtc, default 03:30), modelled on OrphanedFileCleanupBackgroundService.
/// It is safe to leave running: until a Super Admin switches retention on (the live setting
/// Outreach.RetentionEnforced) a run only lists and audits what it would anonymise and changes nothing.
/// Only prospects of email campaigns are ever considered. One run failing never stops the next day's.
/// </summary>
public class OutreachRetentionBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutreachRetentionBackgroundService> _logger;
    private readonly IConfiguration _configuration;

    public OutreachRetentionBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<OutreachRetentionBackgroundService> logger,
        IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = CalculateDelayUntilNextRun();
            _logger.LogInformation("Outreach retention job will next run in {Delay}", delay);

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await RunAsync();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<OutreachRetentionService>();
            var result = await service.RunAsync(DateTime.UtcNow);
            _logger.LogInformation(
                "Outreach retention run ({Mode}): {Candidates} due, {Anonymised} anonymised, {ResearchCleared} research cleared, {Postponed} postponed, {Failed} failed.",
                result.IsEnforced ? "enforced" : "preview", result.Candidates, result.Anonymised, result.ResearchCleared, result.Postponed, result.Failed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The outreach retention run failed.");
        }
    }

    private TimeSpan CalculateDelayUntilNextRun()
    {
        var scheduled = _configuration.GetValue<string>("OutreachRetention:ScheduledTimeUtc", "03:30");
        var scheduledTime = TimeOnly.TryParse(scheduled, out var parsed) ? parsed : new TimeOnly(3, 30);

        var now = DateTime.UtcNow;
        var todayScheduled = now.Date.Add(scheduledTime.ToTimeSpan());
        return todayScheduled > now ? todayScheduled - now : todayScheduled.AddDays(1) - now;
    }
}

using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Services.Outreach;

namespace Portal.Web.BackgroundServices;

/// <summary>
/// The inbox reader (R34.8). Off unless OutreachOptions.EnableInboxReader is true in the configuration and the
/// options validate, so no mailbox is contacted by default. Each cycle reads every Approved reply mailbox once
/// (read-only), then waits InboxPollSeconds. A cycle that fails is logged and the next one starts on time; sending
/// never depends on it, because manual recording stays available (R34.26).
/// </summary>
public class OutreachInboxReaderBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutreachInboxReaderBackgroundService> _logger;
    private readonly OutreachOptions _options;
    private readonly OutreachSettingsProvider _settings;

    public OutreachInboxReaderBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<OutreachInboxReaderBackgroundService> logger,
        Microsoft.Extensions.Options.IOptions<OutreachOptions> options,
        OutreachSettingsProvider settings)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _options = options.Value;
        _settings = settings;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.EnableInboxReader)
        {
            _logger.LogInformation("Outreach inbox reader is disabled via configuration.");
            return;
        }

        var problems = _options.Validate();
        if (problems.Count > 0)
        {
            _logger.LogError("Outreach inbox reader is disabled: invalid OutreachOptions. {Problems}", string.Join(" ", problems));
            return;
        }

        var interval = TimeSpan.FromSeconds(_options.InboxPollSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunCycleAsync(stoppingToken);

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException ex)
            {
                break;
            }
        }
    }

    private async Task RunCycleAsync(CancellationToken stoppingToken)
    {
        try
        {
            var snapshot = await _settings.GetAsync(stoppingToken);
            using var scope = _scopeFactory.CreateScope();
            scope.ServiceProvider.GetRequiredService<OutreachOptionsSnapshot>().Options = snapshot;

            var reader = scope.ServiceProvider.GetRequiredService<InboxReaderService>();
            var summary = await reader.PollAllAsync(DateTime.UtcNow, stoppingToken);
            if (summary.MailboxesPolled > 0 || summary.MailboxesFailed > 0)
                _logger.LogInformation(
                    "Outreach inbox reader: {Polled} mailbox(es) read, {Skipped} skipped, {Failed} failed, {Messages} message(s), {AutoOutcomes} automatic outcome(s), {Replies} reply(ies).",
                    summary.MailboxesPolled, summary.MailboxesSkipped, summary.MailboxesFailed, summary.MessagesProcessed, summary.AutoOutcomes, summary.Replies);

            // Digest and reminder for automatic outcomes that wait for review (R34.23, R34.24); throttled inside.
            var notified = await scope.ServiceProvider.GetRequiredService<OutcomeReviewNotifier>().RunAsync(DateTime.UtcNow);
            if (notified.DigestsSent > 0 || notified.RemindersSent > 0)
                _logger.LogInformation("Outreach outcome review: {Digests} digest(s) and {Reminders} reminder(s) sent.",
                    notified.DigestsSent, notified.RemindersSent);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogError("Outreach inbox reader: the cycle failed: {Type}", ex.GetType().Name);
        }
    }
}

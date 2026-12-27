using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Portal.Web.Services.Outreach;

namespace Portal.Web.BackgroundServices;

/// <summary>
/// The cold outreach dispatcher (design flow 3, R13), modelled on NotificationDispatcherBackgroundService:
/// a BackgroundService with a Task.Delay loop and one DI scope per unit of work. It stays off unless
/// OutreachOptions.EnableDispatcher is set and the options validate (R30.5). Before anything is
/// sent it runs the restart recovery (R13.10), retrying until the database can be read. Each cycle
/// processes the Sender_Accounts in parallel, bounded by MaxParallelAccounts, each account in its own
/// scope and strictly serial; an exception in one account is logged and the others continue (R13.11).
/// A cycle whose preparation cannot read the database is skipped (R30.4).
/// </summary>
public class OutreachDispatcherBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutreachDispatcherBackgroundService> _logger;
    // The configuration file values: the master switch, poll interval and parallelism are
    // configuration only (R36.2). The live settings come from the provider, once per cycle.
    private readonly OutreachOptions _options;
    private readonly OutreachSettingsProvider _settings;
    private readonly DateTime _processStartedUtc = DateTime.UtcNow;

    // Lease owner for this process: identifies the instance, contains nothing secret.
    private readonly string _instance = CreateInstanceId();

    public OutreachDispatcherBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<OutreachDispatcherBackgroundService> logger,
        Microsoft.Extensions.Options.IOptions<OutreachOptions> options,
        OutreachSettingsProvider settings)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _options = options.Value;
        _settings = settings;
    }

    /// <summary>A scope whose OutreachOptions is the cycle's snapshot (R36.5).</summary>
    private IServiceScope CreateCycleScope(OutreachOptions snapshot)
    {
        var scope = _scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<OutreachOptionsSnapshot>().Options = snapshot;
        return scope;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.EnableDispatcher)
        {
            _logger.LogInformation("Outreach dispatcher is disabled via configuration.");
            return;
        }

        var problems = _options.Validate();
        if (problems.Count > 0)
        {
            _logger.LogError("Outreach dispatcher is disabled: invalid OutreachOptions. {Problems}", string.Join(" ", problems));
            await RaiseAlertAsync("dispatcher-options", "The outreach dispatcher did not start because OutreachOptions are invalid: " + string.Join(" ", problems));
            return;
        }

        var interval = TimeSpan.FromSeconds(_options.PollIntervalSeconds);

        // R13.10: nothing is processed until the restart recovery has run.
        while (!stoppingToken.IsCancellationRequested && !await TryRecoverAsync())
        {
            if (!await DelayAsync(interval, stoppingToken))
                return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunCycleAsync(stoppingToken);
            if (!await DelayAsync(interval, stoppingToken))
                break;
        }
    }

    private async Task<bool> TryRecoverAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var dispatch = scope.ServiceProvider.GetRequiredService<OutreachDispatchService>();
            var recovered = await dispatch.RecoverAfterRestartAsync(_processStartedUtc);
            if (recovered > 0)
                _logger.LogWarning("Outreach dispatcher: {Count} message(s) left in Sending were set to Unknown after a restart.", recovered);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Outreach dispatcher: restart recovery failed; nothing is sent until it succeeds.");
            return false;
        }
    }

    private async Task RunCycleAsync(CancellationToken stoppingToken)
    {
        List<DispatchAccount> accounts;
        List<Portal.Infrastructure.Entities.Outreach.DeliveryFailureRule> rules;
        OutreachOptions snapshot;
        try
        {
            // Read at most once per cycle; every account of the cycle uses this snapshot (R36.5).
            snapshot = await _settings.GetAsync(stoppingToken);
            using var scope = CreateCycleScope(snapshot);
            var dispatch = scope.ServiceProvider.GetRequiredService<OutreachDispatchService>();
            var ruleRepository = scope.ServiceProvider.GetRequiredService<DeliveryFailureRuleRepository>();

            // Rules are read every cycle, so edits apply without a restart (R33.10).
            rules = await ruleRepository.GetActiveAsync();

            // Auto_Approve (R11.11): clean first emails of campaigns that switched it on are approved before the cycle looks
            // for work, so an import is picked up within one cycle. A failure here never stops the cycle.
            try
            {
                var approval = await scope.ServiceProvider.GetRequiredService<AutoApprovalService>().ApproveEligibleAsync();
                if (approval.Approved > 0)
                    _logger.LogInformation("Outreach dispatcher: {Approved} first email(s) auto-approved in {Campaigns} campaign(s), {Left} left in Draft.",
                        approval.Approved, approval.Campaigns, approval.LeftInDraft);
                if (approval.FailedCampaigns > 0)
                    _logger.LogError("Outreach dispatcher: automatic approval failed for {Failed} campaign(s); last: {LastError}. They are tried again next cycle.",
                        approval.FailedCampaigns, approval.LastError);
            }
            catch (Exception ex)
            {
                _logger.LogError("Outreach dispatcher: automatic approval failed: {Type}", ex.GetType().Name);
            }

            accounts = await dispatch.PrepareCycleAsync(DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Outreach dispatcher: the cycle could not be prepared and is skipped.");
            return;
        }

        if (accounts.Count == 0)
            return;

        try
        {
            await Parallel.ForEachAsync(accounts,
                new ParallelOptions { MaxDegreeOfParallelism = _options.MaxParallelAccounts, CancellationToken = stoppingToken },
                async (account, token) =>
                {
                    try
                    {
                        using var scope = CreateCycleScope(snapshot);
                        var dispatch = scope.ServiceProvider.GetRequiredService<OutreachDispatchService>();
                        var result = await dispatch.ProcessAccountAsync(account, rules, _instance, token);
                        if (result is not (DispatchStepResult.NothingDue or DispatchStepResult.OutsideSendWindow
                            or DispatchStepResult.WaitingForSpacing or DispatchStepResult.LeaseHeld))
                            _logger.LogInformation("Outreach dispatcher: sender account {SenderAccountId} of business {BusinessId}: {Result}.",
                                account.SenderAccountId, account.BusinessId, result);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // Shutting down.
                    }
                    catch (Exception ex)
                    {
                        // R13.11: logged without secrets; a message left in Sending waits for the restart rule.
                        _logger.LogError("Outreach dispatcher: sender account {SenderAccountId} of business {BusinessId} failed: {Type}: {Message}",
                            account.SenderAccountId, account.BusinessId, ex.GetType().Name, SmtpOutcomeClassifier.Redact(ex.Message));
                    }
                });
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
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
            _logger.LogError(ex, "Outreach dispatcher: alert {Key} could not be raised.", key);
        }
    }

    private static string CreateInstanceId()
    {
        var id = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        return id.Length > 100 ? id[^100..] : id;
    }

    private static async Task<bool> DelayAsync(TimeSpan interval, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(interval, stoppingToken);
            return true;
        }
        catch (OperationCanceledException ex)
        {
            return false;
        }
    }
}

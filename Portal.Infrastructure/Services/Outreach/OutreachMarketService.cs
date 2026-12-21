using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// The markets a campaign, a compliance policy or an evaluation group can use (migration 243).
/// A code is accepted when the market exists and is active. Rows that already use a market that
/// was switched off later keep working; only choosing it again is refused.
/// </summary>
public class OutreachMarketService
{
    private readonly OutreachMarketRepository _repository;

    public OutreachMarketService(OutreachMarketRepository repository)
    {
        _repository = repository;
    }

    /// <summary>Every market, active first in the configured order (a form shows the switched-off ones only when a row still uses them).</summary>
    public Task<List<OutreachMarket>> GetAllAsync() => _repository.GetAllAsync();

    /// <summary>The markets that can be chosen now, in the configured order.</summary>
    public async Task<List<OutreachMarket>> GetActiveAsync()
    {
        try
        {
            return (await _repository.GetAllAsync()).Where(market => market.IsActive).ToList();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Active markets, plus the one a row already uses even when it has been switched off.</summary>
    public async Task<List<OutreachMarket>> GetChoicesAsync(string? currentCode)
    {
        try
        {
            var all = await _repository.GetAllAsync();
            return all.Where(market => market.IsActive || string.Equals(market.Code, currentCode, StringComparison.Ordinal)).ToList();
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The active market for a code (any letter case, trimmed), or null when it is unknown or switched off.</summary>
    public async Task<OutreachMarket?> FindActiveAsync(string? code)
    {
        try
        {
            var normalised = code?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(normalised) || normalised.Length != 2)
                return null;
            var market = await _repository.GetByCodeAsync(normalised);
            return market is { IsActive: true } ? market : null;
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The market for a code even when it is switched off (to show a name for existing rows), or null.</summary>
    public Task<OutreachMarket?> FindAsync(string? code) =>
        string.IsNullOrWhiteSpace(code) ? Task.FromResult<OutreachMarket?>(null) : _repository.GetByCodeAsync(code.Trim().ToUpperInvariant());

    public const string ChooseMarketMessage = "Choose a market from the list.";
}

using System.Data;
using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Data;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>
/// Runs several outreach repository calls in one database transaction on the scoped
/// PortalDbContext (for example a kill switch: flag, cancellations and audit together, R25.3).
/// The outreach repositories enlist in the context transaction automatically. When a transaction
/// is already open the work joins it; otherwise it commits on success and rolls back on error.
/// </summary>
public class OutreachTransaction
{
    private readonly PortalDbContext _context;

    public OutreachTransaction(PortalDbContext context)
    {
        _context = context;
    }

    public async Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        if (_context.Database.CurrentTransaction != null)
            return await work();

        await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        try
        {
            var result = await work();
            await transaction.CommitAsync();
            return result;
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public Task RunAsync(Func<Task> work) => RunAsync(async () =>
    {
        await work();
        return true;
    });
}

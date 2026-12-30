using Microsoft.EntityFrameworkCore;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities;

namespace Portal.Infrastructure.Services;

/// <summary>
/// Shared queries over [revenue].[ExternalSalesRecord].
/// ExternalSalesRecord has a global tenant query filter, but callers such as background jobs have no
/// current tenant, so these helpers bypass it and scope explicitly by businessId.
/// </summary>
public static class ExternalSalesQueries
{
    /// <summary>Active records of the given business (tenant filter bypassed, explicit BusinessId).</summary>
    public static IQueryable<ExternalSalesRecord> Active(PortalDbContext db, int businessId)
    {
        return db.ExternalSalesRecords
            .IgnoreQueryFilters()
            .Where(r => r.BusinessId == businessId && r.IsActive);
    }

    /// <summary>Restricts records to TransactionDate within [start, end] inclusive.</summary>
    public static IQueryable<ExternalSalesRecord> InRange(IQueryable<ExternalSalesRecord> query, DateOnly start, DateOnly end)
    {
        return query.Where(r => r.TransactionDate >= start && r.TransactionDate <= end);
    }
}

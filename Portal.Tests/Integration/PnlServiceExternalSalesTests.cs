using Microsoft.EntityFrameworkCore;
using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Services;
using Xunit;

namespace Portal.Tests.Integration;

/// <summary>
/// Verifies that PnlService revenue = non-voided payments + NetAmount of active external sales
/// for the business and period, using an in-memory EF Core database.
/// </summary>
public class PnlServiceExternalSalesTests : IDisposable
{
    private const int TestBusinessId = 1;
    private const int OtherBusinessId = 2;

    private readonly string _databaseName = $"PnlExternal_{Guid.NewGuid()}";
    private readonly PortalDbContext _dbContext;
    private readonly PnlService _service;

    private static readonly DateOnly PeriodStart = new(2026, 11, 1);
    private static readonly DateOnly PeriodEnd = new(2026, 11, 30);

    public PnlServiceExternalSalesTests()
    {
        _dbContext = CreateContext(TestBusinessId);
        _service = new PnlService(_dbContext, CreateTenant(TestBusinessId));
    }

    public void Dispose()
    {
        _dbContext.Database.EnsureDeleted();
        _dbContext.Dispose();
    }

    private static ICurrentTenantService CreateTenant(int businessId)
    {
        var tenantMock = new Mock<ICurrentTenantService>();
        tenantMock.Setup(t => t.CurrentBusinessId).Returns(businessId);
        return tenantMock.Object;
    }

    private PortalDbContext CreateContext(int tenantBusinessId)
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseInMemoryDatabase(databaseName: _databaseName)
            .Options;
        return new PortalDbContext(options, CreateTenant(tenantBusinessId));
    }

    private static ExternalSalesRecord Record(int businessId, DateOnly date, decimal net, decimal vat, bool isActive = true)
    {
        return new ExternalSalesRecord
        {
            BusinessId = businessId,
            TransactionDate = date,
            NetAmount = net,
            VatAmount = vat,
            TotalAmount = net + vat,
            IsActive = isActive,
            CreatedAtUtc = DateTime.UtcNow
        };
    }

    private static PnlPeriodRequest Request() => new()
    {
        PeriodType = PnlPeriodType.Custom,
        CustomStartDate = PeriodStart,
        CustomEndDate = PeriodEnd
    };

    [Fact]
    public async Task Revenue_IsPaymentsPlusExternalNet()
    {
        _dbContext.Payments.Add(new Payment
        {
            BusinessId = TestBusinessId,
            Amount = 100m,
            PaymentDateUtc = new DateTime(2026, 11, 10),
            CreatedAtUtc = DateTime.UtcNow
        });
        _dbContext.ExternalSalesRecords.Add(Record(TestBusinessId, new DateOnly(2026, 11, 17), 79.00m, 15.01m));
        await _dbContext.SaveChangesAsync();

        var summary = await _service.GetSummaryAsync(Request());

        // Net (79.00) is added, not the total (94.01).
        Assert.Equal(179.00m, summary.Revenue);
        Assert.True(summary.HasData);
    }

    [Fact]
    public async Task Revenue_InactiveExternalRecordIsExcluded()
    {
        _dbContext.ExternalSalesRecords.AddRange(
            Record(TestBusinessId, new DateOnly(2026, 11, 17), 79.00m, 15.01m),
            Record(TestBusinessId, new DateOnly(2026, 11, 18), 500.00m, 95.00m, isActive: false));
        await _dbContext.SaveChangesAsync();

        var summary = await _service.GetSummaryAsync(Request());

        Assert.Equal(79.00m, summary.Revenue);
    }

    [Fact]
    public async Task Revenue_OtherBusinessIsExcluded()
    {
        _dbContext.ExternalSalesRecords.AddRange(
            Record(TestBusinessId, new DateOnly(2026, 11, 17), 79.00m, 15.01m),
            Record(OtherBusinessId, new DateOnly(2026, 11, 17), 1000.00m, 190.00m));
        await _dbContext.SaveChangesAsync();

        var summary = await _service.GetSummaryAsync(Request());

        Assert.Equal(79.00m, summary.Revenue);
    }

    [Fact]
    public async Task Revenue_RecordOutsideRangeIsExcluded_BoundariesIncluded()
    {
        _dbContext.ExternalSalesRecords.AddRange(
            Record(TestBusinessId, new DateOnly(2026, 10, 31), 10m, 0m),
            Record(TestBusinessId, new DateOnly(2026, 11, 1), 20m, 0m),
            Record(TestBusinessId, new DateOnly(2026, 11, 30), 30m, 0m),
            Record(TestBusinessId, new DateOnly(2026, 12, 1), 40m, 0m));
        await _dbContext.SaveChangesAsync();

        var summary = await _service.GetSummaryAsync(Request());

        Assert.Equal(50m, summary.Revenue);
    }

    [Fact]
    public async Task Trend_PreviousYearRevenueIncludesExternal()
    {
        _dbContext.ExternalSalesRecords.AddRange(
            Record(TestBusinessId, new DateOnly(2026, 11, 17), 100m, 19m),
            Record(TestBusinessId, new DateOnly(2025, 11, 17), 50m, 9.5m));
        await _dbContext.SaveChangesAsync();

        var summary = await _service.GetSummaryAsync(Request());

        Assert.NotNull(summary.Trend);
        Assert.Equal(50m, summary.Trend!.PreviousRevenue);
        Assert.Equal(100m, summary.Revenue);
        Assert.Equal(100m, summary.Trend.RevenueChange);
    }

    [Fact]
    public async Task Snapshot_UsesExplicitBusinessWhenTenantDiffers()
    {
        _dbContext.ExternalSalesRecords.AddRange(
            Record(TestBusinessId, new DateOnly(2026, 11, 17), 79.00m, 15.01m),
            Record(OtherBusinessId, new DateOnly(2026, 11, 17), 1000.00m, 190.00m));
        await _dbContext.SaveChangesAsync();

        // Background-job style: the current tenant is a different business than the one requested.
        using var otherTenantContext = CreateContext(99);
        var service = new PnlService(otherTenantContext, CreateTenant(99));

        var snapshot = await service.ComputeSnapshotAsync(TestBusinessId, PeriodStart, PeriodEnd);

        Assert.Equal(79.00m, snapshot.Revenue);
    }
}

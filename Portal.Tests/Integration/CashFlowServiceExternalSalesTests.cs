using Microsoft.EntityFrameworkCore;
using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities;
using Portal.Infrastructure.Services;
using Xunit;

namespace Portal.Tests.Integration;

/// <summary>
/// Verifies external platform sales in the Cash Flow projection: 6-month run-rate per source
/// (at least 2 months of data) plus records dated inside the horizon, on TotalAmount.
/// </summary>
public class CashFlowServiceExternalSalesTests : IDisposable
{
    private const int TestBusinessId = 1;
    private const int OtherBusinessId = 2;

    private readonly PortalDbContext _dbContext;
    private readonly CashFlowService _service;
    private readonly DateOnly _today = DateOnly.FromDateTime(DateTime.UtcNow);

    public CashFlowServiceExternalSalesTests()
    {
        var tenantMock = new Mock<ICurrentTenantService>();
        tenantMock.Setup(t => t.CurrentBusinessId).Returns(TestBusinessId);

        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseInMemoryDatabase(databaseName: $"CashFlowExternal_{Guid.NewGuid()}")
            .Options;

        _dbContext = new PortalDbContext(options, tenantMock.Object);
        _service = new CashFlowService(_dbContext);

        _dbContext.ExternalPlatforms.AddRange(
            new ExternalPlatform { Id = 1, BusinessId = TestBusinessId, Name = "Chaplin Pro", PlatformCode = "CHP", IsActive = true, CreatedAtUtc = DateTime.UtcNow },
            new ExternalPlatform { Id = 2, BusinessId = TestBusinessId, Name = "Shop Two", PlatformCode = "SH2", IsActive = true, CreatedAtUtc = DateTime.UtcNow });
        _dbContext.SaveChanges();
    }

    public void Dispose()
    {
        _dbContext.Database.EnsureDeleted();
        _dbContext.Dispose();
    }

    private void AddRecord(DateOnly date, decimal total, int? platformId = 1, int businessId = TestBusinessId, bool isActive = true)
    {
        _dbContext.ExternalSalesRecords.Add(new ExternalSalesRecord
        {
            BusinessId = businessId,
            ExternalPlatformId = platformId,
            TransactionDate = date,
            NetAmount = total,
            VatAmount = 0m,
            TotalAmount = total,
            IsActive = isActive,
            CreatedAtUtc = DateTime.UtcNow
        });
        _dbContext.SaveChanges();
    }

    private void AddTwoMonthsHistory(decimal first = 100m, decimal second = 200m, int? platformId = 1, int businessId = TestBusinessId, bool isActive = true)
    {
        AddRecord(_today.AddMonths(-1), first, platformId, businessId, isActive);
        AddRecord(_today.AddMonths(-2), second, platformId, businessId, isActive);
    }

    [Fact]
    public async Task RunRate_IsSumOverDistinctMonths_AndRaisesTotalInflows()
    {
        AddTwoMonthsHistory(100m, 200m); // average 150 per month

        var result = await _service.GetProjectionAsync(TestBusinessId, 60);

        var source = Assert.Single(result.ExternalInflows);
        Assert.Equal("Chaplin Pro", source.SourceName);
        Assert.Equal(150m, source.AverageMonthlyAmount);
        Assert.Equal(2, source.MonthsOfData);
        Assert.Equal(Math.Round(150m / 30m * 60, 2), source.ProjectedAmount);
        Assert.Equal(0m, source.DatedAmount);
        Assert.Equal(300m, result.TotalInflows);
    }

    [Fact]
    public async Task RunRate_TwoRecordsInSameMonthCountAsOneMonth()
    {
        AddRecord(_today.AddMonths(-1), 100m);
        AddRecord(_today.AddMonths(-2), 60m);
        AddRecord(_today.AddMonths(-2), 40m); // same month as previous: 2 months, total 200

        var result = await _service.GetProjectionAsync(TestBusinessId, 30);

        var source = Assert.Single(result.ExternalInflows);
        Assert.Equal(100m, source.AverageMonthlyAmount);
        Assert.Equal(2, source.MonthsOfData);
        Assert.Equal(100m, result.TotalInflows);
    }

    [Fact]
    public async Task RunRate_SourceWithOneMonthOfHistoryIsExcluded()
    {
        AddRecord(_today.AddMonths(-1), 500m, platformId: 2);

        var result = await _service.GetProjectionAsync(TestBusinessId, 30);

        Assert.Empty(result.ExternalInflows);
        Assert.Equal(0m, result.TotalInflows);
    }

    [Fact]
    public async Task InactiveRecords_AreExcluded()
    {
        AddTwoMonthsHistory(isActive: false);
        AddRecord(_today.AddDays(3), 99m, isActive: false);

        var result = await _service.GetProjectionAsync(TestBusinessId, 30);

        Assert.Empty(result.ExternalInflows);
        Assert.Equal(0m, result.TotalInflows);
    }

    [Fact]
    public async Task OtherBusinessRecords_AreExcluded()
    {
        AddTwoMonthsHistory(businessId: OtherBusinessId);
        AddRecord(_today.AddDays(3), 99m, businessId: OtherBusinessId);

        var result = await _service.GetProjectionAsync(TestBusinessId, 30);

        Assert.Empty(result.ExternalInflows);
        Assert.Equal(0m, result.TotalInflows);
    }

    [Fact]
    public async Task DatedRecord_IsAddedOnItsDate_AndNotInRunRate()
    {
        AddTwoMonthsHistory(100m, 200m);
        AddRecord(_today.AddDays(5), 94.01m);

        var result = await _service.GetProjectionAsync(TestBusinessId, 30);

        var source = Assert.Single(result.ExternalInflows);
        Assert.Equal(150m, source.AverageMonthlyAmount); // dated record is not part of the run-rate history
        Assert.Equal(150m, source.ProjectedAmount);
        Assert.Equal(94.01m, source.DatedAmount);
        Assert.Equal(150m + 94.01m, result.TotalInflows);

        var dayBefore = result.DailyBalances.Single(d => d.Date == _today.AddDays(4)).Balance;
        var onDay = result.DailyBalances.Single(d => d.Date == _today.AddDays(5)).Balance;
        Assert.Equal(Math.Round(5m + 94.01m, 2), Math.Round(onDay - dayBefore, 2));
    }

    [Fact]
    public async Task RecordDatedToday_IsCountedOnce()
    {
        AddRecord(_today, 80m);

        var result = await _service.GetProjectionAsync(TestBusinessId, 30);

        var source = Assert.Single(result.ExternalInflows);
        Assert.Equal(80m, source.DatedAmount);
        Assert.Equal(0m, source.ProjectedAmount);
        Assert.Equal(80m, result.TotalInflows);
        Assert.Equal(80m, result.DailyBalances.First().Balance);
        Assert.Equal(80m, result.ProjectedBalance);
    }

    [Fact]
    public async Task ProjectedBalance_IsStartingPlusExternalMinusOutflows()
    {
        _dbContext.CashFlowSettings.Add(new CashFlowSettings
        {
            BusinessId = TestBusinessId,
            StartingBalance = 1000m,
            AlertThreshold = 0m,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        // Outflows: 300 per month over 2 months (average 300 -> 300 over 30 days).
        _dbContext.Purchases.AddRange(
            new Purchase { BusinessId = TestBusinessId, ExpenseCategoryId = 1, InvoiceDate = _today.AddMonths(-1), TotalAmount = 300m, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow },
            new Purchase { BusinessId = TestBusinessId, ExpenseCategoryId = 1, InvoiceDate = _today.AddMonths(-2), TotalAmount = 300m, CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow });
        _dbContext.SaveChanges();

        AddTwoMonthsHistory(100m, 200m); // run-rate 150 over 30 days
        AddRecord(_today.AddDays(10), 50m);

        var result = await _service.GetProjectionAsync(TestBusinessId, 30);

        Assert.Equal(150m + 50m, result.TotalInflows);
        Assert.Equal(300m, result.TotalOutflows);
        Assert.Equal(1000m + 150m + 50m - 300m, result.ProjectedBalance);
    }
}

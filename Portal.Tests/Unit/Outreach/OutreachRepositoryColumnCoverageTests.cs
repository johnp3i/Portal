using Microsoft.EntityFrameworkCore;
using Moq;
using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Guards the raw-SQL read queries of the outreach repositories (and the two sales repositories
/// whose column lists the outreach migration extended) against the "required column was not
/// present in the results" failure: every mapped scalar column of the entity must be named in the
/// repository's SelectColumns constant. Same approach as RepositorySqlColumnCoverageTests; needs
/// no database.
/// </summary>
public class OutreachRepositoryColumnCoverageTests : IDisposable
{
    private readonly PortalDbContext _context;

    public OutreachRepositoryColumnCoverageTests()
    {
        var options = new DbContextOptionsBuilder<PortalDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        var tenantMock = new Mock<ICurrentTenantService>();
        tenantMock.Setup(t => t.CurrentBusinessId).Returns(1);
        _context = new PortalDbContext(options, tenantMock.Object);
    }

    public void Dispose()
    {
        _context.Database.EnsureDeleted();
        _context.Dispose();
    }

    public static IEnumerable<object[]> Cases()
    {
        yield return new object[] { typeof(BusinessEnhancedModule), BusinessEnhancedModuleRepository.SelectColumns };
        yield return new object[] { typeof(CompliancePolicy), CompliancePolicyRepository.SelectColumns };
        yield return new object[] { typeof(OutreachProfile), OutreachProfileRepository.SelectColumns };
        yield return new object[] { typeof(AuditEntry), AuditEntryRepository.SelectColumns };
        yield return new object[] { typeof(SenderAccount), SenderAccountRepository.SelectColumns };
        yield return new object[] { typeof(ReadinessItem), ReadinessItemRepository.SelectColumns };
        yield return new object[] { typeof(CampaignLimit), CampaignLimitRepository.SelectColumns };
        yield return new object[] { typeof(CampaignTestMailbox), CampaignTestMailboxRepository.SelectColumns };
        yield return new object[] { typeof(OutreachMessage), OutreachMessageRepository.SelectColumns };
        yield return new object[] { typeof(Suppression), SuppressionRepository.SelectColumns };
        yield return new object[] { typeof(ProspectEligibility), ProspectEligibilityRepository.SelectColumns };
        yield return new object[] { typeof(ProspectEligibility), ProspectEligibilityRepository.SelectColumnsQualified };
        yield return new object[] { typeof(OutcomeRecord), OutcomeRepository.SelectColumns };
        yield return new object[] { typeof(SendAttempt), SendAttemptRepository.SelectColumnsQualified };
        yield return new object[] { typeof(DeliveryFailureRule), DeliveryFailureRuleRepository.SelectColumns };
        yield return new object[] { typeof(Prospect), ProspectRepository.SelectColumns };
        yield return new object[] { typeof(ProspectCampaign), ProspectCampaignRepository.SelectColumns };
        yield return new object[] { typeof(ReplyMailbox), ReplyMailboxRepository.SelectColumns };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void SelectColumns_CoverEveryMappedColumn(Type entityType, string selectColumns)
    {
        var entity = _context.Model.FindEntityType(entityType)
            ?? throw new InvalidOperationException($"{entityType.Name} is not mapped in PortalDbContext.");

        var required = entity.GetProperties()
            .Where(property => !property.IsShadowProperty())
            .Select(property => property.GetColumnName())
            .ToList();

        Assert.NotEmpty(required);

        var missing = required
            .Where(column => !selectColumns.Contains($"[{column}]", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.True(missing.Count == 0,
            $"{entityType.Name} SELECT list is missing [{string.Join(", ", missing)}]; EF Core would fail to materialise it.");
    }

    [Fact]
    public void OutreachEntities_HaveNoTenantQueryFilter()
    {
        // The dispatcher runs without a tenant; a global filter would silently hide every row.
        var outreachTypes = new[]
        {
            typeof(BusinessEnhancedModule), typeof(SenderAccount), typeof(OutreachProfile), typeof(CompliancePolicy),
            typeof(DeliveryFailureRule), typeof(CampaignLimit), typeof(CampaignTestMailbox), typeof(ReadinessItem),
            typeof(ProspectEligibility), typeof(OutreachMessage), typeof(SendAttempt), typeof(SenderDailyQuota),
            typeof(CampaignDailyQuota), typeof(OutcomeRecord), typeof(Suppression), typeof(AuditEntry)
        };

        foreach (var type in outreachTypes)
        {
            var entity = _context.Model.FindEntityType(type);
            Assert.NotNull(entity);
            Assert.Null(entity!.GetQueryFilter());
        }
    }
}

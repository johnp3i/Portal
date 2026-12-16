using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 14.1: a sender on a withdrawn platform host is held by the claim re-check, never sent
/// through and never cancelled by it (R1.17). The other inputs are left minimal on purpose; only
/// the platform host check is asserted.
/// </summary>
public class DispatchChecksPlatformHostTests
{
    private static readonly OutreachOptions Options = new();

    [Fact]
    public void WithdrawnPlatformHost_IsATemporaryHold()
    {
        var result = DispatchChecks.Evaluate(Input(isPlatformHostPermitted: false), Options);

        var failure = Assert.Single(result.Failures, f => f.Name == DispatchCheckNames.PlatformHostPermitted);
        Assert.False(failure.IsPermanent);
        Assert.False(result.CanSend);
    }

    [Fact]
    public void PermittedHost_AddsNoPlatformHostFailure()
    {
        var result = DispatchChecks.Evaluate(Input(isPlatformHostPermitted: true), Options);

        Assert.DoesNotContain(result.Failures, f => f.Name == DispatchCheckNames.PlatformHostPermitted);
    }

    private static DispatchCheckInput Input(bool isPlatformHostPermitted) => new()
    {
        Message = new OutreachMessage
        {
            BusinessId = 1,
            ProspectCampaignId = 1,
            ProspectId = 1,
            MessageSequence = 1,
            RecipientAddress = "info@prospect.example",
            Subject = "Subject",
            Body = "Body",
            OptOutToken = "token"
        },
        Eligibility = new EligibilityInput(),
        OptOutBaseUrl = "https://portal.example",
        IsPlatformHostPermitted = isPlatformHostPermitted,
        LocalToday = new DateOnly(2026, 12, 15),
        NowUtc = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc)
    };
}

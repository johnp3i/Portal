using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 14.6 (R32.5, R24.10): a market policy that is not Approved (Draft, Suspended or missing) and
/// an incomplete go-live checklist hold a real message at the claim re-check: the failures are
/// temporary, so the message waits in the queue and is never cancelled. Dry-run messages ignore both
/// (R23). Only these checks are asserted; the other inputs are left minimal on purpose.
/// </summary>
public class DispatchChecksPolicyTests
{
    private static readonly OutreachOptions Options = new();

    [Fact]
    public void PolicyNotApproved_IsATemporaryHold_ForARealMessage()
    {
        var result = DispatchChecks.Evaluate(Input(isDryRun: false, isPolicyApproved: false, isGoLiveComplete: true), Options);

        var failure = Assert.Single(result.Failures, f => f.Name == DispatchCheckNames.PolicyApproved);
        Assert.False(failure.IsPermanent);
        Assert.False(result.CanSend);
    }

    [Fact]
    public void GoLiveIncomplete_IsATemporaryHold_ForARealMessage()
    {
        var result = DispatchChecks.Evaluate(Input(isDryRun: false, isPolicyApproved: true, isGoLiveComplete: false), Options);

        var failure = Assert.Single(result.Failures, f => f.Name == DispatchCheckNames.GoLiveComplete);
        Assert.False(failure.IsPermanent);
    }

    [Fact]
    public void ApprovedPolicyAndCompleteGoLive_AddNoPolicyOrGoLiveFailure()
    {
        var result = DispatchChecks.Evaluate(Input(isDryRun: false, isPolicyApproved: true, isGoLiveComplete: true), Options);

        Assert.DoesNotContain(result.Failures, f => f.Name is DispatchCheckNames.PolicyApproved or DispatchCheckNames.GoLiveComplete);
    }

    [Fact]
    public void DryRun_IgnoresThePolicyAndTheGoLiveChecklist()
    {
        var result = DispatchChecks.Evaluate(Input(isDryRun: true, isPolicyApproved: false, isGoLiveComplete: false), Options);

        Assert.DoesNotContain(result.Failures, f => f.Name is DispatchCheckNames.PolicyApproved or DispatchCheckNames.GoLiveComplete);
    }

    private static DispatchCheckInput Input(bool isDryRun, bool isPolicyApproved, bool isGoLiveComplete) => new()
    {
        Message = new OutreachMessage
        {
            BusinessId = 1,
            ProspectCampaignId = 1,
            ProspectId = 1,
            MessageSequence = 1,
            IsDryRun = isDryRun,
            RecipientAddress = "info@prospect.example",
            Subject = "Subject",
            Body = "Body",
            OptOutToken = "token"
        },
        Eligibility = new EligibilityInput(),
        OptOutBaseUrl = "https://portal.example",
        IsPlatformHostPermitted = true,
        IsPolicyApproved = isPolicyApproved,
        IsGoLiveComplete = isGoLiveComplete,
        TestMailboxCount = 1,
        LocalToday = new DateOnly(2026, 12, 15),
        NowUtc = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc)
    };
}

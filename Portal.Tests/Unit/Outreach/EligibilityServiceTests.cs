using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 8.9: the email eligibility decision (R8.1, R8.3, R8.9, R8.11, R12.10, R21.14). Tests the
/// pure <see cref="EligibilityService.Evaluate"/>, which every caller (prospect page, approval,
/// dispatcher) uses; exact-domain suppression matching is covered by the SQL test
/// Suppression_DomainMatchesExactDomainOnly_AndInsertIsIdempotent.
/// </summary>
public class EligibilityServiceTests
{
    private static readonly OutreachOptions Options = new();

    [Fact]
    public void FullyEligibleProspect_MeetsEveryCondition()
    {
        var result = EligibilityService.Evaluate(EligibleInput(), Options);

        Assert.True(result.IsEligible);
        Assert.Empty(result.Missing);
        Assert.DoesNotContain(result.Conditions, c => c.Name == EligibilityConditions.Approval);
    }

    public static IEnumerable<object[]> MissingConditionCases()
    {
        yield return new object[] { EligibleInput() with { Email = null }, EligibilityConditions.BusinessEmail };
        yield return new object[] { EligibleInput() with { Email = "not-an-address" }, EligibilityConditions.BusinessEmail };
        yield return new object[]
        {
            EligibleInput() with { ResearchSourceUrl = null, Eligibility = Eligibility(evidenceUrl: null) },
            EligibilityConditions.EvidenceUrl
        };
        yield return new object[] { EligibleInput() with { Eligibility = Eligibility(isVerified: false) }, EligibilityConditions.Verified };
        yield return new object[] { EligibleInput() with { Eligibility = null }, EligibilityConditions.Verified };
        yield return new object[] { EligibleInput() with { Eligibility = Eligibility(legalStatus: null) }, EligibilityConditions.LegalStatus };
        yield return new object[] { EligibleInput() with { IsSuppressed = true }, EligibilityConditions.NotSuppressed };
        yield return new object[] { EligibleInput() with { LastActivitySentiment = EligibilityService.SentimentNegative }, EligibilityConditions.NoStopPoint };
        yield return new object[] { EligibleInput() with { ProspectStatus = EligibilityService.ProspectStatusConverted }, EligibilityConditions.ProspectOpen };
        yield return new object[] { EligibleInput() with { ProspectStatus = EligibilityService.ProspectStatusDisqualified }, EligibilityConditions.ProspectOpen };
        yield return new object[] { EligibleInput() with { HasValidApproval = false }, EligibilityConditions.Approval };
    }

    [Theory]
    [MemberData(nameof(MissingConditionCases))]
    public void EachMissingCondition_IsReportedByName(EligibilityInput input, string expectedMissing)
    {
        var result = EligibilityService.Evaluate(input, Options);

        Assert.False(result.IsEligible);
        Assert.Contains(result.Missing, c => c.Name == expectedMissing);
        Assert.All(result.Missing, c => Assert.False(string.IsNullOrWhiteSpace(c.Detail)));
    }

    [Theory]
    [InlineData("someone@gmail.com")]
    [InlineData("someone@HOTMAIL.co.uk")]
    public void FreeWebmailAddress_IsNotEligible(string email)
    {
        var result = EligibilityService.Evaluate(EligibleInput() with { Email = email }, Options);

        Assert.Equal(new[] { EligibilityConditions.NotFreeWebmail }, result.Missing.Select(c => c.Name));
    }

    [Theory]
    [InlineData("sole trader")]
    [InlineData("partnership")]
    [InlineData("PLC")]
    public void UnlistedLegalStatus_IsNotEligible(string legalStatus)
    {
        var result = EligibilityService.Evaluate(EligibleInput() with { Eligibility = Eligibility(legalStatus: legalStatus) }, Options);

        Assert.Equal(new[] { EligibilityConditions.LegalStatus }, result.Missing.Select(c => c.Name));
    }

    [Theory]
    [InlineData("limited company")]
    [InlineData("Limited Company")]
    [InlineData("  LLP ")]
    public void ListedLegalStatus_IsEligible_IgnoringCaseAndSpaces(string legalStatus)
    {
        var result = EligibilityService.Evaluate(EligibleInput() with { Eligibility = Eligibility(legalStatus: legalStatus) }, Options);

        Assert.True(result.IsEligible);
    }

    [Fact]
    public void EvidenceUrl_OrResearchSource_EitherSatisfiesTheEvidenceCondition()
    {
        var onlyEvidence = EligibleInput() with { ResearchSourceUrl = null };
        var onlySource = EligibleInput() with { Eligibility = Eligibility(evidenceUrl: null) };

        Assert.True(EligibilityService.Evaluate(onlyEvidence, Options).IsEligible);
        Assert.True(EligibilityService.Evaluate(onlySource, Options).IsEligible);
    }

    [Fact]
    public void NonNegativeLastContact_IsNotAStopPoint()
    {
        Assert.True(EligibilityService.Evaluate(EligibleInput() with { LastActivitySentiment = 1 }, Options).IsEligible);
        Assert.True(EligibilityService.Evaluate(EligibleInput() with { LastActivitySentiment = 2 }, Options).IsEligible);
    }

    [Theory]
    [InlineData("info@acme.example", LocalPartKind.RoleBased)]
    [InlineData("jane.doe@acme.example", LocalPartKind.Named)]
    public void LocalPart_IsClassified_WithoutAffectingEligibility(string email, LocalPartKind expected)
    {
        var result = EligibilityService.Evaluate(EligibleInput() with { Email = email }, Options);

        Assert.Equal(expected, result.LocalPartKind);
        Assert.True(result.IsEligible);
    }

    internal static EligibilityInput EligibleInput() => new()
    {
        Email = "jane.doe@acme.example",
        ResearchSourceUrl = "https://acme.example/about",
        ProspectStatus = 1,
        Eligibility = Eligibility(),
        IsSuppressed = false,
        LastActivitySentiment = null
    };

    internal static ProspectEligibility Eligibility(string? legalStatus = "limited company",
        string? evidenceUrl = "https://registry.example/acme", bool isVerified = true) => new()
    {
        BusinessId = 1,
        ProspectId = 1,
        CorporateLegalStatus = legalStatus,
        EligibilityEvidenceUrl = evidenceUrl,
        IsEmailVerified = isVerified,
        VerifiedByUserId = isVerified ? "user-1" : null,
        VerifiedAtUtc = isVerified ? DateTime.UtcNow : null
    };
}

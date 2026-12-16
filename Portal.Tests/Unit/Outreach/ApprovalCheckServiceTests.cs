using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Unit.Outreach;

/// <summary>
/// Task 8.9: the shared approval checks (R10.15, R11.1, R11.7, R11.8, R18.7, R18.8). Tests the pure
/// <see cref="ApprovalCheckService.Check"/>, used by manual approval, the Review_Queue and later
/// auto-approval. The check takes no Compliance_Policy: approval never needs an Approved policy,
/// only sending does (R32.6); that the stored policy version is empty is covered by the SQL test
/// Approve_WithoutApprovedPolicy_StoresNoPolicyVersion.
/// </summary>
public class ApprovalCheckServiceTests
{
    private static readonly OutreachOptions Options = new();

    [Fact]
    public void CompleteDraft_CanBeApproved_AndHashesItsText()
    {
        var input = ValidInput();

        var result = ApprovalCheckService.Check(input, Options);

        Assert.True(result.CanApprove, string.Join(" | ", result.Problems));
        Assert.Equal(OutreachTextRules.ComputeContentHash(input.Message.Subject, input.Message.Body), result.ContentHash);
    }

    [Fact]
    public void FollowUp_CannotBeApprovedThroughManualApproval()
    {
        var input = ValidInput(message => message.MessageSequence = 2);

        var result = ApprovalCheckService.Check(input, Options);

        Assert.False(result.CanApprove);
        Assert.Contains(result.Problems, p => p.Contains("follow-up review"));

        // The same follow-up passes when checked by the follow-up review (not manual approval).
        Assert.True(ApprovalCheckService.Check(input with { IsManualApproval = false }, Options).CanApprove);
    }

    [Theory]
    [InlineData(OutreachMessageStatus.Approved)]
    [InlineData(OutreachMessageStatus.Queued)]
    [InlineData(OutreachMessageStatus.Accepted)]
    [InlineData(OutreachMessageStatus.Cancelled)]
    public void OnlyDraft_CanBeApproved(OutreachMessageStatus status)
    {
        var result = ApprovalCheckService.Check(ValidInput(message => message.Status = status), Options);

        Assert.Contains("Only a Draft message can be approved.", result.Problems);
    }

    [Fact]
    public void FreeWebmailAddress_BlocksApproval()
    {
        var input = ValidInput(message => message.RecipientAddress = "someone@gmail.com", "someone@gmail.com");

        var result = ApprovalCheckService.Check(input, Options);

        Assert.Contains(result.Problems, p => p.StartsWith(EligibilityConditions.NotFreeWebmail));
    }

    [Fact]
    public void UnlistedLegalStatus_BlocksApproval()
    {
        var input = ValidInput();
        input = input with { Eligibility = input.Eligibility with { Eligibility = EligibilityServiceTests.Eligibility(legalStatus: "sole trader") } };

        var result = ApprovalCheckService.Check(input, Options);

        Assert.Contains(result.Problems, p => p.StartsWith(EligibilityConditions.LegalStatus));
    }

    [Fact]
    public void SuppressedRecipient_BlocksApproval()
    {
        var input = ValidInput();
        input = input with { Eligibility = input.Eligibility with { IsSuppressed = true } };

        var result = ApprovalCheckService.Check(input, Options);

        Assert.Contains("The recipient is suppressed.", result.Problems);
    }

    [Fact]
    public void ApprovalCondition_IsNotPartOfTheApprovalCheck()
    {
        // Condition (e) is the approval itself (R8.11), so a missing approval never blocks approving.
        var input = ValidInput();
        input = input with { Eligibility = input.Eligibility with { HasValidApproval = false } };

        Assert.True(ApprovalCheckService.Check(input, Options).CanApprove);
    }

    [Fact]
    public void MissingSignature_BlocksApproval()
    {
        var input = ValidInput();
        input.Sender!.Signature = "  ";

        var result = ApprovalCheckService.Check(input, Options);

        Assert.Contains(result.Problems, p => p.StartsWith("Missing for the email:") && p.Contains("Signature"));
    }

    [Theory]
    [InlineData("LegalEntityName", "Legal entity name")]
    [InlineData("RegisteredOfficeAddress", "Registered office address")]
    [InlineData("PrivacyNoticeUrl", "Privacy notice URL")]
    [InlineData("ContactEmail", "Contact email")]
    public void MissingFooterElement_BlocksApproval(string property, string expectedName)
    {
        var input = ValidInput();
        typeof(OutreachProfile).GetProperty(property)!.SetValue(input.Profile, "");

        var result = ApprovalCheckService.Check(input, Options);

        Assert.Contains(result.Problems, p => p.StartsWith("Missing for the email:") && p.Contains(expectedName));
    }

    [Fact]
    public void MissingResearchSource_BlocksApproval()
    {
        var input = ValidInput();
        input.Prospect!.ResearchSourceUrl = null;

        var result = ApprovalCheckService.Check(input, Options);

        Assert.Contains(result.Problems, p => p.StartsWith("Missing for the email:") && p.Contains("Research source"));
    }

    [Fact]
    public void MissingSenderOrProfile_BlocksApproval()
    {
        var result = ApprovalCheckService.Check(ValidInput() with { Sender = null, Profile = null }, Options);

        Assert.Contains("The campaign has no sender account.", result.Problems);
        Assert.Contains("The campaign has no outreach profile.", result.Problems);
    }

    [Theory]
    [InlineData("See https://acme-tools.example/demo for details.")]
    [InlineData("Have a look at www.acme-tools.example when you can.")]
    [InlineData("Reply to sales@acme-tools.example if useful.")]
    public void LinkOrAddressInText_BlocksApproval(string body)
    {
        var result = ApprovalCheckService.Check(ValidInput(message => message.Body = body), Options);

        Assert.False(result.CanApprove);
        Assert.NotEmpty(result.ForbiddenText);
    }

    [Fact]
    public void InvalidOptOutToken_BlocksApproval()
    {
        var result = ApprovalCheckService.Check(ValidInput(message => message.OptOutToken = "short"), Options);

        Assert.Contains("The opt-out link is missing or invalid.", result.Problems);
    }

    [Fact]
    public void RecipientChangedAfterDraft_BlocksApproval()
    {
        var input = ValidInput();
        input.Prospect!.Email = "other.person@acme.example";

        var result = ApprovalCheckService.Check(input, Options);

        Assert.Contains("The prospect's email address changed after the draft was created.", result.Problems);
    }

    [Fact]
    public void OverlongSubject_BlocksApproval()
    {
        var result = ApprovalCheckService.Check(
            ValidInput(message => message.Subject = new string('s', OutreachTextRules.MaxSubjectLength + 1)), Options);

        Assert.Contains(result.Problems, p => p.StartsWith("The subject is longer than"));
    }

    // ------------------------------------------------------------------ helpers

    private static ApprovalCheckInput ValidInput(Action<OutreachMessage>? change = null, string? prospectEmail = null)
    {
        var email = prospectEmail ?? "jane.doe@acme.example";
        var message = new OutreachMessage
        {
            Id = 10,
            BusinessId = 1,
            ProspectCampaignId = 1,
            ProspectId = 1,
            MessageSequence = 1,
            Status = OutreachMessageStatus.Draft,
            RecipientAddress = email,
            Subject = "Speaker coordination at Acme",
            Body = "Hello Jane,\n\nWe help event teams keep speakers and files in one place.\n\nWould a short look help?",
            OptOutToken = OptOutTokenGenerator.NewToken()
        };
        change?.Invoke(message);

        return new ApprovalCheckInput
        {
            Message = message,
            Prospect = new Prospect
            {
                Id = 1,
                BusinessId = 1,
                ProspectCampaignId = 1,
                Name = "Acme Events",
                Email = email,
                ResearchSourceUrl = "https://acme.example/about",
                Status = 1
            },
            Eligibility = EligibilityServiceTests.EligibleInput() with { Email = email },
            Sender = new SenderAccount
            {
                Id = 1,
                BusinessId = 1,
                Host = "mail.example.test",
                Username = "sender@pro.example",
                FromAddress = "sender@pro.example",
                DisplayName = "Sender",
                TimeZoneId = "Europe/London",
                Status = SenderAccountStatus.Active,
                Signature = "John Smith\n3 Inventors"
            },
            Profile = new OutreachProfile
            {
                Id = 1,
                BusinessId = 1,
                ProfileName = "UK pilot",
                PlatformName = "Chaplin Pro",
                ProductUrl = "https://chaplin.example",
                LegalEntityName = "3 Inventors Limited",
                RegistrationJurisdiction = "England and Wales",
                RegisteredOfficeAddress = "1 High Street, London",
                PrivacyNoticeUrl = "https://3inventors.example/privacy",
                ContactEmail = "privacy@3inventors.example",
                OptOutWording = "Reply or use the link to stop these emails."
            },
            CompanyRegistrationNumber = null,
            OptOutBaseUrl = Options.OptOutBaseUrl
        };
    }
}

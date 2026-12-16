using Moq;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Entities.Sales;
using Portal.Infrastructure.Models.Sales;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// The confirm side of the prospect import (task 8.6) against real SQL Server: the same decision
/// the preview shows must be what the confirm writes. Covers new drafts, re-import replacing a
/// Draft, a message past Draft keeping its text, an address change, and call campaigns writing
/// nothing. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OutreachImportSqlTests
{
    private const int BusinessId = OutreachSqlFixture.BusinessId;
    private const int CampaignId = OutreachSqlFixture.CampaignId;

    private readonly OutreachSqlFixture _fixture;

    public OutreachImportSqlTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task NewProspect_CreatesFirstEmailAndFollowUpDrafts_AndStoresEligibilityFields()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var (extension, messages, eligibility) = Create(context);
        var campaign = EmailCampaign();
        var row = Row("Info@NewDrafts.example", "First subject", "First body", "Follow subject", "Follow body");

        var preview = Preview(row);
        await extension.AnalyzeAsync(BusinessId, campaign, preview);
        Assert.True(row.Outreach!.WillCreateDraft);
        Assert.True(row.Outreach.WillCreateFollowUpDraft);
        Assert.Equal(2, preview.DraftsToCreate);

        var prospectId = await _fixture.InsertProspectAsync(row.Email);
        var result = new ProspectImportResult();
        await extension.ApplyAsync(BusinessId, campaign, row, prospectId, isExistingProspect: false, previousNormalizedEmail: null, result);

        Assert.Equal(2, result.DraftsCreated);
        var first = await messages.GetRealByDispatchKeyAsync(BusinessId, CampaignId, prospectId, 1);
        var follow = await messages.GetRealByDispatchKeyAsync(BusinessId, CampaignId, prospectId, 2);
        Assert.Equal(OutreachMessageStatus.Draft, first!.Status);
        Assert.Equal("info@newdrafts.example", first.RecipientAddress);
        Assert.Equal("First subject", first.Subject);
        Assert.False(first.IsManuallyEdited);
        Assert.Null(first.FollowUpReviewState);
        Assert.Equal(FollowUpReviewState.NotDue, follow!.FollowUpReviewState);
        Assert.NotEqual(first.OptOutToken, follow.OptOutToken);

        var stored = await eligibility.GetByProspectAsync(BusinessId, prospectId);
        Assert.Equal("limited company", stored!.CorporateLegalStatus);
        Assert.Equal("https://registry.example/company", stored.EligibilityEvidenceUrl);
    }

    [SkippableFact]
    public async Task ReImport_ReplacesDraftText_KeepsSameText_AndNeverDuplicates()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var (extension, messages, _) = Create(context);
        var campaign = EmailCampaign();
        var prospectId = await ImportNewAsync(extension, campaign, Row("info@reimport.example", "Old subject", "Old body"));

        // Same text: nothing changes.
        var same = Row("info@reimport.example", "Old subject", "Old body", duplicateOf: prospectId);
        var sameResult = await ReImportAsync(extension, campaign, same, prospectId, "info@reimport.example");
        Assert.Equal(0, sameResult.DraftsCreated + sameResult.DraftsUpdated + sameResult.ContentConflicts);

        // New text: the Draft is replaced in place.
        var changed = Row("info@reimport.example", "New subject", "New body", duplicateOf: prospectId);
        var changedResult = await ReImportAsync(extension, campaign, changed, prospectId, "info@reimport.example");
        Assert.Equal(0, changedResult.DraftsCreated);
        Assert.Equal(1, changedResult.DraftsUpdated);

        var message = await messages.GetRealByDispatchKeyAsync(BusinessId, CampaignId, prospectId, 1);
        Assert.Equal("New subject", message!.Subject);
        Assert.Equal("New body", message.Body);
        Assert.False(message.IsManuallyEdited);
        Assert.Equal(1, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[OutreachMessage] WHERE [ProspectId] = {prospectId}")));
    }

    [SkippableFact]
    public async Task ReImport_MessagePastDraft_KeepsItsText_AndCountsConflict()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var (extension, messages, _) = Create(context);
        var campaign = EmailCampaign();
        var prospectId = await ImportNewAsync(extension, campaign, Row("info@conflict.example", "Approved subject", "Approved body"));

        var draft = await messages.GetRealByDispatchKeyAsync(BusinessId, CampaignId, prospectId, 1);
        Assert.True(await messages.ApproveAsync(draft!.Id, BusinessId, new string('d', 64), "user-1", ApprovalKind.Manual, 1, null));

        var changed = Row("info@conflict.example", "Other subject", "Other body", duplicateOf: prospectId);
        var result = await ReImportAsync(extension, campaign, changed, prospectId, "info@conflict.example");

        Assert.True(changed.Outreach!.HasContentConflict);
        Assert.Equal(1, result.ContentConflicts);
        Assert.Equal(0, result.DraftsUpdated);
        var approved = await messages.GetRealByDispatchKeyAsync(BusinessId, CampaignId, prospectId, 1);
        Assert.Equal(OutreachMessageStatus.Approved, approved!.Status);
        Assert.Equal("Approved subject", approved.Subject);
    }

    [SkippableFact]
    public async Task ReImport_AddressChange_ClearsVerification_AndRepointsDrafts()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var (extension, messages, eligibility) = Create(context);
        var campaign = EmailCampaign();
        var prospectId = await ImportNewAsync(extension, campaign, Row("info@oldaddress.example", "Subject", "Body"));
        Assert.True(await eligibility.SetVerifiedAsync(BusinessId, prospectId, "user-1", "https://oldaddress.example/contact"));

        await _fixture.ScalarAsync($"UPDATE [sales].[Prospect] SET [Email] = N'sales@newaddress.example', [NormalizedEmail] = N'sales@newaddress.example' WHERE [Id] = {prospectId}");
        var moved = Row("Sales@NewAddress.example", "Subject", "Body", duplicateOf: prospectId);
        await ReImportAsync(extension, campaign, moved, prospectId, "info@oldaddress.example");

        Assert.False((await eligibility.GetByProspectAsync(BusinessId, prospectId))!.IsEmailVerified);
        var draft = await messages.GetRealByDispatchKeyAsync(BusinessId, CampaignId, prospectId, 1);
        Assert.Equal("sales@newaddress.example", draft!.RecipientAddress);
    }

    [SkippableFact]
    public async Task CallCampaign_WritesNoDraftsAndNoEligibilityFields()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var (extension, _, eligibility) = Create(context);
        var campaign = EmailCampaign();
        campaign.OutreachChannel = OutreachChannel.Call;
        var row = Row("info@callcampaign.example", "Subject", "Body", "Follow subject", "Follow body");

        var preview = Preview(row);
        await extension.AnalyzeAsync(BusinessId, campaign, preview);
        Assert.Equal(0, preview.DraftsToCreate);

        var prospectId = await _fixture.InsertProspectAsync(row.Email);
        var result = new ProspectImportResult();
        await extension.ApplyAsync(BusinessId, campaign, row, prospectId, isExistingProspect: false, previousNormalizedEmail: null, result);

        Assert.Equal(0, result.DraftsCreated);
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[OutreachMessage] WHERE [ProspectId] = {prospectId}")));
        Assert.Null(await eligibility.GetByProspectAsync(BusinessId, prospectId));
    }

    [SkippableFact]
    public async Task EmailCampaign_OfABusinessWithoutAnEnabledGrant_WritesNoDraftsAndNoEligibilityFields()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var gate = new Mock<IOutreachGateService>();
        gate.Setup(g => g.IsEntitledAsync(BusinessId)).ReturnsAsync(false);
        var (extension, _, eligibility) = Create(context, gate.Object);
        var campaign = EmailCampaign();
        var row = Row("info@nogrant.example", "Subject", "Body");

        var preview = Preview(row);
        await extension.AnalyzeAsync(BusinessId, campaign, preview);
        Assert.False(preview.IsEmailCampaign);
        Assert.Equal(0, preview.DraftsToCreate);
        Assert.Contains("not enabled for this business", preview.OutreachNotice);

        var prospectId = await _fixture.InsertProspectAsync(row.Email);
        var result = new ProspectImportResult();
        await extension.ApplyAsync(BusinessId, campaign, row, prospectId, isExistingProspect: false, previousNormalizedEmail: null, result);

        Assert.Equal(0, result.DraftsCreated);
        Assert.Equal(0, Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT COUNT(*) FROM [outreach].[OutreachMessage] WHERE [ProspectId] = {prospectId}")));
        Assert.Null(await eligibility.GetByProspectAsync(BusinessId, prospectId));
    }

    // ------------------------------------------------------------------ helpers

    private static (OutreachImportExtension Extension, OutreachMessageRepository Messages, ProspectEligibilityRepository Eligibility)
        Create(Portal.Infrastructure.Data.PortalDbContext context, IOutreachGateService? gate = null)
    {
        var options = new OutreachOptions();
        var prospects = new ProspectRepository(context);
        var messages = new OutreachMessageRepository(context);
        var eligibility = new ProspectEligibilityRepository(context);
        var suppression = new SuppressionService(new SuppressionRepository(context), messages, new AuditEntryRepository(context));
        var eligibilityService = new EligibilityService(prospects, eligibility, suppression, options);
        return (new OutreachImportExtension(prospects, messages, eligibility, suppression, eligibilityService, options, gate), messages, eligibility);
    }

    private static ProspectCampaign EmailCampaign() => new()
    {
        Id = CampaignId,
        BusinessId = BusinessId,
        Name = "Pilot campaign",
        OutreachChannel = OutreachChannel.Email,
        MarketCode = "UK",
        MaxFollowUps = 1,
        IsDryRun = false
    };

    private static ProspectImportRow Row(string email, string subject, string body,
        string? followSubject = null, string? followBody = null, int? duplicateOf = null) => new()
    {
        RowNumber = 2,
        Name = "Prospect",
        Email = email,
        ResearchSourceUrl = "https://source.example/about",
        CorporateLegalStatus = "limited company",
        EligibilityEvidenceUrl = "https://registry.example/company",
        OutreachSubject = subject,
        OutreachBody = body,
        FollowUpSubject = followSubject,
        FollowUpBody = followBody,
        IsDuplicate = duplicateOf.HasValue,
        DuplicateOfId = duplicateOf
    };

    private static ProspectImportPreview Preview(ProspectImportRow row) => new()
    {
        ProspectCampaignId = CampaignId,
        HasOutreachColumns = true,
        Rows = new List<ProspectImportRow> { row }
    };

    /// <summary>Preview, insert and confirm one new row, as the import does; returns the prospect id.</summary>
    private async Task<int> ImportNewAsync(OutreachImportExtension extension, ProspectCampaign campaign, ProspectImportRow row)
    {
        await extension.AnalyzeAsync(BusinessId, campaign, Preview(row));
        var prospectId = await _fixture.InsertProspectAsync(row.Email);
        var result = new ProspectImportResult();
        await extension.ApplyAsync(BusinessId, campaign, row, prospectId, isExistingProspect: false, previousNormalizedEmail: null, result);
        Assert.True(result.DraftsCreated >= 1);
        return prospectId;
    }

    private static async Task<ProspectImportResult> ReImportAsync(OutreachImportExtension extension, ProspectCampaign campaign,
        ProspectImportRow row, int prospectId, string previousNormalizedEmail)
    {
        await extension.AnalyzeAsync(BusinessId, campaign, Preview(row));
        var result = new ProspectImportResult();
        await extension.ApplyAsync(BusinessId, campaign, row, prospectId, isExistingProspect: true, previousNormalizedEmail, result);
        return result;
    }
}

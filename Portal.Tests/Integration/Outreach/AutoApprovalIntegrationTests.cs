using Portal.Infrastructure.Data;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Task 21.4 against real SQL Server: Auto_Approve (R5.20 to R5.22, R11.11 to R11.15). It can be switched on only at 30 manual
/// approvals, off revokes the automatic approvals, a clean first email is approved as automatic with the id of the user who
/// switched it on, and a follow-up, an edited, a revoked or a dry-run message never is. A message that fails a check stays a
/// Draft with the reasons recorded. Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class AutoApprovalIntegrationTests
{
    private const string OperatorId = "operator-auto";
    private const string CleanBody = "Hello,\n\nWe help event teams keep speakers and files in one place.\n\nWould a short look help?";

    private readonly OutreachSqlFixture _fixture;

    public AutoApprovalIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------ the switch

    [SkippableFact]
    public async Task SwitchingOn_IsRefusedBelow30ManualApprovals_AndAcceptedAt30()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        await AddManualApprovalsAsync(setup, 29);

        var refused = await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, true, OperatorId);

        Assert.False(refused.Success);
        Assert.Contains("29", refused.Message);
        Assert.Contains("30", refused.Message);
        Assert.False(await IsAutoApproveAsync(setup));

        await AddManualApprovalsAsync(setup, 1);
        var accepted = await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, true, OperatorId);

        Assert.True(accepted.Success, accepted.Message);
        Assert.True(await IsAutoApproveAsync(setup));
        Assert.Equal(1, await AuditCountAsync(setup.BusinessId, "AutoApprove", setup.CampaignId, "SwitchedOn"));
    }

    [SkippableFact]
    public async Task OnlyManualApprovals_OfRealFirstEmails_CountTowardsTheUnlock()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        await AddManualApprovalsAsync(setup, 29);
        // A follow-up and a dry-run email approved by hand do not count.
        await ApproveManuallyAsync(setup, await InsertDraftAsync(setup, "followup@count.example", sequence: 2));
        await ApproveManuallyAsync(setup, await InsertDraftAsync(setup, "dry@count.example", isDryRun: true));

        var result = await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, true, OperatorId);

        Assert.False(result.Success);
        Assert.Equal(29, await Service(setup).CountManualApprovalsAsync(setup.BusinessId));
    }

    [SkippableFact]
    public async Task SwitchingOff_RevokesTheAutomaticApprovals_ButNotTheManualOnes()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync();
        var automatic = await InsertDraftAsync(setup, "auto@off.example");
        var manual = await InsertDraftAsync(setup, "manual@off.example");
        await ApproveManuallyAsync(setup, manual);
        await Service(setup).ApproveEligibleAsync();
        Assert.Equal(ApprovalKind.Auto, (await GetAsync(setup, automatic)).ApprovalKind);

        var result = await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, false, OperatorId);

        Assert.True(result.Success, result.Message);
        Assert.False(await IsAutoApproveAsync(setup));
        var revoked = await GetAsync(setup, automatic);
        Assert.Equal(OutreachMessageStatus.Draft, revoked.Status);
        Assert.Null(revoked.ApprovalKind);
        Assert.Equal(OutreachMessageStatus.Approved, (await GetAsync(setup, manual)).Status);
        Assert.Equal(1, await AuditCountAsync(setup.BusinessId, "OutreachMessage", automatic, "ApprovalRevoked"));
        Assert.Equal(1, await AuditCountAsync(setup.BusinessId, "AutoApprove", setup.CampaignId, "SwitchedOff"));
    }

    [SkippableFact]
    public async Task ASwitchOnlyForEmailCampaigns_AndOnlyWhenItChanges()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync();

        // Already on: nothing changes, nothing is recorded twice.
        Assert.True((await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, true, OperatorId)).Success);
        Assert.Equal(1, await AuditCountAsync(setup.BusinessId, "AutoApprove", setup.CampaignId, "SwitchedOn"));

        await _fixture.ScalarAsync($"UPDATE [sales].[ProspectCampaign] SET [OutreachChannelTypeId] = 1 WHERE [Id] = {setup.CampaignId}; SELECT 1;");
        Assert.False((await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, false, OperatorId)).Success);
    }

    // ------------------------------------------------------------------ approving

    [SkippableFact]
    public async Task ACleanFirstEmail_IsApprovedAsAutomatic_WithTheUserWhoSwitchedItOn()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync();
        var message = await InsertDraftAsync(setup, "clean@auto.example");

        var summary = await Service(setup).ApproveEligibleAsync();

        Assert.True(summary.Approved >= 1);
        var approved = await GetAsync(setup, message);
        Assert.Equal(OutreachMessageStatus.Approved, approved.Status);
        Assert.Equal(ApprovalKind.Auto, approved.ApprovalKind);
        Assert.Equal(OperatorId, approved.ApprovedByUserId);
        Assert.Equal(OutreachTextRules.ComputeContentHash("Speaker coordination", CleanBody), approved.ApprovedContentHash);
        Assert.NotNull(approved.ApprovedAtUtc);
        Assert.NotNull(approved.ApprovedPolicyVersion);
        Assert.Null(approved.FailedConditions);
        Assert.Equal(1, await AuditCountAsync(setup.BusinessId, "OutreachMessage", message, "AutoApproved"));
    }

    [SkippableFact]
    public async Task AFollowUp_AnEditedEmail_ARevokedEmail_AndADryRunEmail_AreNeverApprovedAutomatically()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync();
        var followUp = await InsertDraftAsync(setup, "follow@never.example", sequence: 2);
        var edited = await InsertDraftAsync(setup, "edited@never.example");
        await _fixture.ScalarAsync($"UPDATE [outreach].[OutreachMessage] SET [IsManuallyEdited] = 1 WHERE [Id] = {edited}; SELECT 1;");
        var revoked = await InsertDraftAsync(setup, "revoked@never.example");
        await _fixture.ScalarAsync($@"
            INSERT INTO [outreach].[AuditEntry] ([BusinessId], [EntityType], [EntityId], [ActionType], [ActedByUserId], [Detail])
            VALUES ({setup.BusinessId}, N'OutreachMessage', {revoked}, N'ApprovalRevoked', N'{OperatorId}', N'Revoked: not yet'); SELECT 1;");
        var dryRun = await InsertDraftAsync(setup, "dry@never.example", isDryRun: true);

        await Service(setup).ApproveEligibleAsync();

        foreach (var id in new[] { followUp, edited, revoked, dryRun })
            Assert.Equal(OutreachMessageStatus.Draft, (await GetAsync(setup, id)).Status);
    }

    [SkippableFact]
    public async Task AMessageThatFailsACheck_StaysDraft_WithTheReasonsRecorded()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync();
        var unverified = await InsertDraftAsync(setup, "unverified@fail.example", verify: false);
        var withLink = await InsertDraftAsync(setup, "link@fail.example", body: "Hello,\n\nSee www.northside.example for more.");
        var clean = await InsertDraftAsync(setup, "clean@fail.example");

        await Service(setup).ApproveEligibleAsync();

        Assert.Equal(OutreachMessageStatus.Approved, (await GetAsync(setup, clean)).Status);
        foreach (var id in new[] { unverified, withLink })
        {
            var message = await GetAsync(setup, id);
            Assert.Equal(OutreachMessageStatus.Draft, message.Status);
            Assert.False(string.IsNullOrWhiteSpace(message.FailedConditions));
        }
    }

    [SkippableFact]
    public async Task NothingIsApproved_WhileTheMarketPolicyIsNotApproved()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync(approvePolicy: false);
        var message = await InsertDraftAsync(setup, "nopolicy@auto.example");

        await Service(setup).ApproveEligibleAsync();

        var stored = await GetAsync(setup, message);
        Assert.Equal(OutreachMessageStatus.Draft, stored.Status);
        Assert.Contains("compliance policy", stored.FailedConditions, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task ASenderWithoutASignature_BlocksTheApproval()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync();
        await _fixture.ScalarAsync($"UPDATE [outreach].[SenderAccount] SET [Signature] = NULL WHERE [Id] = {setup.SenderId}; SELECT 1;");
        var message = await InsertDraftAsync(setup, "nosig@auto.example");

        await Service(setup).ApproveEligibleAsync();

        var stored = await GetAsync(setup, message);
        Assert.Equal(OutreachMessageStatus.Draft, stored.Status);
        Assert.Contains("signature", stored.FailedConditions, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task ASwitchNotMadeThroughTheService_ApprovesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        await AddManualApprovalsAsync(setup, 30);
        await ApprovePolicyAsync(setup);
        await _fixture.ScalarAsync($"UPDATE [sales].[ProspectCampaign] SET [IsAutoApprove] = 1 WHERE [Id] = {setup.CampaignId}; SELECT 1;");
        var message = await InsertDraftAsync(setup, "direct@auto.example");

        await Service(setup).ApproveEligibleAsync();

        Assert.Equal(OutreachMessageStatus.Draft, (await GetAsync(setup, message)).Status);
    }

    [SkippableFact]
    public async Task ADryRunOrPausedCampaign_IsSkipped_AndSoIsASwitchedOffOne()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await ReadySetupAsync();
        var message = await InsertDraftAsync(setup, "skipped@auto.example");

        await _fixture.ScalarAsync($"UPDATE [sales].[ProspectCampaign] SET [IsDryRun] = 1 WHERE [Id] = {setup.CampaignId}; SELECT 1;");
        await Service(setup).ApproveEligibleAsync();
        Assert.Equal(OutreachMessageStatus.Draft, (await GetAsync(setup, message)).Status);

        await _fixture.ScalarAsync($"UPDATE [sales].[ProspectCampaign] SET [IsDryRun] = 0, [IsOutreachPaused] = 1 WHERE [Id] = {setup.CampaignId}; SELECT 1;");
        await Service(setup).ApproveEligibleAsync();
        Assert.Equal(OutreachMessageStatus.Draft, (await GetAsync(setup, message)).Status);

        await _fixture.ScalarAsync($"UPDATE [sales].[ProspectCampaign] SET [IsOutreachPaused] = 0 WHERE [Id] = {setup.CampaignId}; SELECT 1;");
        Assert.True((await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, false, OperatorId)).Success);
        await Service(setup).ApproveEligibleAsync();
        Assert.Equal(OutreachMessageStatus.Draft, (await GetAsync(setup, message)).Status);
    }

    // ------------------------------------------------------------------ setup

    private sealed record Setup(int BusinessId, int CampaignId, int SenderId, int ProfileId);

    private AutoApprovalService Service(Setup setup)
    {
        var context = _fixture.CreateContext();
        var options = new OutreachOptions();
        var messages = new OutreachMessageRepository(context);
        var audit = new AuditEntryRepository(context);
        var suppression = new SuppressionService(new SuppressionRepository(context), messages, audit);
        var eligibility = new EligibilityService(new ProspectRepository(context), new ProspectEligibilityRepository(context), suppression, options);
        var checks = new ApprovalCheckService(new ProspectRepository(context), new SenderAccountRepository(context),
            new OutreachProfileRepository(context), eligibility, options);
        var policies = new CompliancePolicyService(new CompliancePolicyRepository(context), audit, new OutreachMarketService(new OutreachMarketRepository(context)));
        return new AutoApprovalService(messages, new ProspectCampaignRepository(context), new SenderAccountRepository(context), checks, policies,
            audit, new OutreachTransaction(context));
    }

    /// <summary>A business with 30 manual approvals, an approved UK policy, and auto-approve switched on through the service.</summary>
    private async Task<Setup> ReadySetupAsync(bool approvePolicy = true)
    {
        var setup = await SeedAsync();
        await AddManualApprovalsAsync(setup, 30);
        if (approvePolicy)
            await ApprovePolicyAsync(setup);
        var result = await Service(setup).SetAutoApproveAsync(setup.BusinessId, setup.CampaignId, true, OperatorId);
        Assert.True(result.Success, result.Message);
        return setup;
    }

    private async Task ApprovePolicyAsync(Setup setup)
    {
        await using var context = _fixture.CreateContext();
        var policies = new CompliancePolicyRepository(context);
        var policyId = await policies.InsertDraftAsync(setup.BusinessId, "UK", "test", null);
        Assert.True((await policies.ApproveAsync(policyId, setup.BusinessId, "admin-1")).IsApproved);
    }

    private async Task AddManualApprovalsAsync(Setup setup, int count)
    {
        for (var i = 0; i < count; i++)
            await ApproveManuallyAsync(setup, await InsertDraftAsync(setup, $"manual{Guid.NewGuid():N}@count.example"));
    }

    private async Task ApproveManuallyAsync(Setup setup, int messageId)
    {
        await using var context = _fixture.CreateContext();
        var repository = new OutreachMessageRepository(context);
        var message = (await repository.GetByIdAsync(messageId, setup.BusinessId))!;
        Assert.True(await repository.ApproveAsync(messageId, setup.BusinessId,
            OutreachTextRules.ComputeContentHash(message.Subject, message.Body), OperatorId, ApprovalKind.Manual, null, null));
    }

    private async Task<OutreachMessage> GetAsync(Setup setup, int messageId)
    {
        await using var context = _fixture.CreateContext();
        return (await new OutreachMessageRepository(context).GetByIdAsync(messageId, setup.BusinessId))!;
    }

    private async Task<bool> IsAutoApproveAsync(Setup setup) =>
        Convert.ToBoolean(await _fixture.ScalarAsync($"SELECT [IsAutoApprove] FROM [sales].[ProspectCampaign] WHERE [Id] = {setup.CampaignId}"));

    private async Task<int> AuditCountAsync(int business, string entityType, int entityId, string action) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            SELECT COUNT(*) FROM [outreach].[AuditEntry]
            WHERE [BusinessId] = {business} AND [EntityType] = N'{entityType}' AND [EntityId] = {entityId} AND [ActionType] = N'{action}'"));

    private async Task<Setup> SeedAsync()
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Auto approve test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Auto " + suffix,
            PlatformName = "Chaplin Pro",
            ProductUrl = "https://chaplin.example",
            LegalEntityName = "3 Inventors Limited",
            RegistrationJurisdiction = "England and Wales",
            RegisteredOfficeAddress = "1 High Street, London",
            PrivacyNoticeUrl = "https://3inventors.example/privacy",
            ContactEmail = "privacy@3inventors.example",
            OptOutWording = "Reply or use the link to stop these emails.",
            OptOutBaseUrl = "https://portal.example"
        });
        var senderId = await new SenderAccountRepository(context).InsertAsync(new SenderAccount
        {
            BusinessId = business,
            Host = "mail.pro.example",
            Port = 465,
            SecurityMode = SmtpSecurityMode.SslOnConnect,
            Username = $"sender{suffix}@pro.example",
            PasswordCipher = "cipher-not-a-secret",
            FromAddress = $"sender{suffix}@pro.example",
            DisplayName = "John Smith",
            DailyCap = 10,
            SendDaysMask = 127,
            SendWindowStartLocal = new TimeOnly(0, 0),
            SendWindowEndLocal = new TimeOnly(23, 59, 59),
            TimeZoneId = "Europe/London",
            Signature = "John Smith"
        });
        var campaignId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[ProspectCampaign]
                ([BusinessId], [Name], [Status], [OutreachChannelTypeId], [SenderAccountId], [OutreachProfileId], [MarketCode], [IsDryRun])
            VALUES ({business}, N'Auto {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        return new Setup(business, campaignId, senderId, profileId);
    }

    /// <summary>An eligible prospect (verified unless told otherwise) with one Draft email.</summary>
    private async Task<int> InsertDraftAsync(Setup setup, string email, byte sequence = 1, bool isDryRun = false,
        string body = CleanBody, bool verify = true)
    {
        var prospectId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({setup.BusinessId}, {setup.CampaignId}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        await using var context = _fixture.CreateContext();
        var eligibility = new ProspectEligibilityRepository(context);
        await eligibility.UpsertImportFieldsAsync(setup.BusinessId, prospectId, "limited company", "https://registry.example/company");
        if (verify)
            Assert.True(await eligibility.SetVerifiedAsync(setup.BusinessId, prospectId, OperatorId, "https://source.example/contact"));

        return await new OutreachMessageRepository(context).InsertAsync(new OutreachMessage
        {
            BusinessId = setup.BusinessId,
            ProspectCampaignId = setup.CampaignId,
            ProspectId = prospectId,
            MessageSequence = sequence,
            SenderAccountId = setup.SenderId,
            OutreachProfileId = setup.ProfileId,
            IsDryRun = isDryRun,
            RecipientAddress = email,
            Subject = "Speaker coordination",
            Body = body,
            OptOutToken = OptOutTokenGenerator.NewToken()
        });
    }
}

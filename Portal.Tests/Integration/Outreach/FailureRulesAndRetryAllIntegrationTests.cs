using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Portal.Infrastructure.Services.Outreach;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Tasks 21.2 and 21.3 against real SQL Server: "Retry all eligible" applies the rules of a single Retry to every Failed email of
/// a campaign and never touches Unknown ones (R33.14); the failure rules admin is for a Super Admin, validates every rule, audits
/// every change platform-wide and takes effect through the active rule list (R33.10).
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class FailureRulesAndRetryAllIntegrationTests
{
    private const string OperatorId = "operator-rules";
    private const string CleanBody = "Hello,\n\nWe help event teams keep speakers and files in one place.\n\nWould a short look help?";

    private readonly OutreachSqlFixture _fixture;

    public FailureRulesAndRetryAllIntegrationTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    // ------------------------------------------------------------------ failure rules admin

    [SkippableFact]
    public async Task OnlyASuperAdmin_MayChangeRules()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);

        var created = await RuleService().SaveAsync(NewRule(), OperatorId, isSuperAdmin: false);
        var toggled = await RuleService().SetActiveAsync(1, false, OperatorId, isSuperAdmin: false);

        Assert.False(created.Success);
        Assert.False(toggled.Success);
    }

    [SkippableFact]
    public async Task ARuleIsCreated_Audited_AndAppliedByTheActiveList_ThenSwitchedOffAndOn()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var marker = "rule-marker-" + Guid.NewGuid().ToString("N");

        // Priority above the seeded 5.7.1 rule, which would win a tie because it is older.
        var created = await RuleService().SaveAsync(NewRule(marker) with { Priority = 900 }, OperatorId, isSuperAdmin: true);
        Assert.True(created.Success, created.Message);
        var id = created.Id!.Value;

        // It is in the active list and the highest priority matching rule wins.
        var rules = await RuleRepository().GetActiveAsync();
        var classification = DeliveryFailureService.Classify(rules, null, "554 5.7.1 " + marker);
        Assert.Equal(id, classification.Rule?.Id);
        Assert.Equal(1, await AuditCountAsync(id, "Created"));

        // Switched off: no longer in the active list, and the change is audited.
        Assert.True((await RuleService().SetActiveAsync(id, false, OperatorId, isSuperAdmin: true)).Success);
        Assert.DoesNotContain(await RuleRepository().GetActiveAsync(), rule => rule.Id == id);
        Assert.Equal(1, await AuditCountAsync(id, "Deactivated"));

        Assert.True((await RuleService().SetActiveAsync(id, true, OperatorId, isSuperAdmin: true)).Success);
        Assert.Contains(await RuleRepository().GetActiveAsync(), rule => rule.Id == id);
        Assert.Equal(1, await AuditCountAsync(id, "Activated"));
    }

    [SkippableFact]
    public async Task AnEdit_IsAudited_WithTheOldAndNewValues_AndRecordsWhoChangedIt()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var marker = "rule-edit-" + Guid.NewGuid().ToString("N");
        var id = (await RuleService().SaveAsync(NewRule(marker), OperatorId, true)).Id!.Value;

        var edited = await RuleService().SaveAsync(NewRule(marker) with { Id = id, Priority = 777, ReasonName = "Edited reason " + marker[..12] }, "admin-2", true);

        Assert.True(edited.Success, edited.Message);
        var stored = (await RuleRepository().GetByIdAsync(id))!;
        Assert.Equal(777, stored.Priority);
        Assert.Equal("admin-2", stored.UpdatedByUserId);
        var detail = Convert.ToString(await _fixture.ScalarAsync($@"
            SELECT TOP (1) [Detail] FROM [outreach].[AuditEntry]
            WHERE [BusinessId] IS NULL AND [EntityType] = N'DeliveryFailureRule' AND [EntityId] = {id} AND [ActionType] = N'Updated'
            ORDER BY [Id] DESC"));
        Assert.Contains("priority 100", detail);
        Assert.Contains("priority 777", detail);
    }

    [SkippableTheory]
    [InlineData("permanent-with-retries")]
    [InlineData("no-criterion")]
    [InlineData("bad-code")]
    [InlineData("no-name")]
    [InlineData("retries-above-maximum")]
    public async Task AnInvalidRule_IsRefused_AndNothingIsWritten(string kind)
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var before = Convert.ToInt32(await _fixture.ScalarAsync("SELECT COUNT(*) FROM [outreach].[DeliveryFailureRule]"));
        var marker = "invalid-" + Guid.NewGuid().ToString("N");
        var input = kind switch
        {
            "permanent-with-retries" => NewRule(marker) with { FailureClass = DeliveryFailureClass.PermanentRecipient, RetryCount = 1 },
            "no-criterion" => NewRule(marker) with { ResponseTextPattern = null, EnhancedStatusCode = null, SmtpReplyCode = null },
            "bad-code" => NewRule(marker) with { EnhancedStatusCode = "five.one" },
            "no-name" => NewRule(marker) with { ReasonName = "  " },
            _ => NewRule(marker) with { FailureClass = DeliveryFailureClass.Temporary, RetryCount = 99 }
        };

        var result = await RuleService().SaveAsync(input, OperatorId, true);

        Assert.False(result.Success);
        Assert.Equal(before, Convert.ToInt32(await _fixture.ScalarAsync("SELECT COUNT(*) FROM [outreach].[DeliveryFailureRule]")));
    }

    // ------------------------------------------------------------------ retry all eligible

    [SkippableFact]
    public async Task RetryAll_RequeuesTheEligibleFailedEmails_SkipsTheRest_AndNeverTouchesUnknown()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync();
        var temporary = await RuleIdAsync(DeliveryFailureClass.Temporary);
        var permanent = await RuleIdAsync(DeliveryFailureClass.PermanentRecipient);

        var eligibleOne = await InsertFailedAsync(setup, "one@retryall.example", temporary);
        var eligibleTwo = await InsertFailedAsync(setup, "two@retryall.example", temporary);
        var permanentFailure = await InsertFailedAsync(setup, "gone@retryall.example", permanent);
        var unknown = await InsertUnknownAsync(setup, "unknown@retryall.example");

        var result = await MessageService(setup).RetryAllEligibleAsync(setup.BusinessId, setup.CampaignId, OperatorId);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.Data!.Requeued);
        Assert.Equal(1, result.Data.Skipped);
        Assert.Contains(result.Data.SkippedReasons, reason => reason.Contains("not a temporary failure"));
        Assert.Contains(await StatusAsync(eligibleOne), new[] { (byte)OutreachMessageStatus.Approved, (byte)OutreachMessageStatus.Queued });
        Assert.Contains(await StatusAsync(eligibleTwo), new[] { (byte)OutreachMessageStatus.Approved, (byte)OutreachMessageStatus.Queued });
        Assert.Equal((byte)OutreachMessageStatus.Failed, await StatusAsync(permanentFailure));
        Assert.Equal((byte)OutreachMessageStatus.Unknown, await StatusAsync(unknown));
        Assert.Equal(2, Convert.ToInt32(await _fixture.ScalarAsync($@"
            SELECT COUNT(*) FROM [outreach].[AuditEntry]
            WHERE [BusinessId] = {setup.BusinessId} AND [EntityType] = N'OutreachMessage' AND [ActionType] = N'Retried'")));
    }

    [SkippableFact]
    public async Task RetryAll_SkipsAnEmailWhenTheMarketPolicyIsNotApproved_OrTheProspectIsNotEligible()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var setup = await SeedAsync(approvePolicy: false);
        var temporary = await RuleIdAsync(DeliveryFailureClass.Temporary);
        var message = await InsertFailedAsync(setup, "nopolicy@retryall.example", temporary);

        var result = await MessageService(setup).RetryAllEligibleAsync(setup.BusinessId, setup.CampaignId, OperatorId);

        Assert.True(result.Success);
        Assert.Equal(0, result.Data!.Requeued);
        Assert.Equal(1, result.Data.Skipped);
        Assert.Equal((byte)OutreachMessageStatus.Failed, await StatusAsync(message));
    }

    [SkippableFact]
    public async Task RetryAll_OfAnotherBusinessesCampaign_ChangesNothing()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        var mine = await SeedAsync();
        var theirs = await SeedAsync();
        var temporary = await RuleIdAsync(DeliveryFailureClass.Temporary);
        var message = await InsertFailedAsync(theirs, "theirs@retryall.example", temporary);

        var result = await MessageService(mine).RetryAllEligibleAsync(mine.BusinessId, theirs.CampaignId, OperatorId);

        Assert.False(result.Success);
        Assert.Equal((byte)OutreachMessageStatus.Failed, await StatusAsync(message));
    }

    // ------------------------------------------------------------------ setup

    private DeliveryFailureRuleRepository RuleRepository() => new(_fixture.CreateContext());

    private DeliveryFailureRuleService RuleService()
    {
        var context = _fixture.CreateContext();
        return new DeliveryFailureRuleService(new DeliveryFailureRuleRepository(context), new AuditEntryRepository(context),
            new OutreachTransaction(context), new OutreachOptions());
    }

    private static DeliveryFailureRuleInput NewRule(string? marker = null) => new()
    {
        ReasonName = "Test rule " + (marker ?? "x")[..Math.Min(40, (marker ?? "x").Length)],
        ResponseTextPattern = marker ?? "no-such-text-" + Guid.NewGuid().ToString("N"),
        EnhancedStatusCode = marker == null ? null : "5.7.1",
        FailureClass = DeliveryFailureClass.PermanentPolicy,
        RetryCount = 0,
        InitialBackoffSeconds = 0,
        Action = DeliveryFailureAction.None,
        IsHardBounce = false,
        Priority = 100,
        IsActive = true
    };

    private async Task<int> AuditCountAsync(int ruleId, string action) =>
        Convert.ToInt32(await _fixture.ScalarAsync($@"
            SELECT COUNT(*) FROM [outreach].[AuditEntry]
            WHERE [BusinessId] IS NULL AND [EntityType] = N'DeliveryFailureRule' AND [EntityId] = {ruleId} AND [ActionType] = N'{action}'"));

    private async Task<int> RuleIdAsync(DeliveryFailureClass failureClass) =>
        Convert.ToInt32(await _fixture.ScalarAsync(
            $"SELECT TOP (1) [Id] FROM [outreach].[DeliveryFailureRule] WHERE [DeliveryFailureClassTypeId] = {(byte)failureClass} AND [IsActive] = 1 ORDER BY [Id]"));

    private async Task<byte> StatusAsync(int message) =>
        Convert.ToByte(await _fixture.ScalarAsync($"SELECT [OutreachMessageStatusTypeId] FROM [outreach].[OutreachMessage] WHERE [Id] = {message}"));

    private sealed record Setup(int BusinessId, int CampaignId, int SenderId, int ProfileId);

    private OutreachMessageService MessageService(Setup setup)
    {
        var context = _fixture.CreateContext();
        var options = new OutreachOptions();
        var messages = new OutreachMessageRepository(context);
        var audit = new AuditEntryRepository(context);
        var prospects = new ProspectRepository(context);
        var suppression = new SuppressionService(new SuppressionRepository(context), messages, audit);
        var eligibility = new EligibilityService(prospects, new ProspectEligibilityRepository(context), suppression, options);
        var checks = new ApprovalCheckService(prospects, new SenderAccountRepository(context), new OutreachProfileRepository(context), eligibility, options);
        var policies = new CompliancePolicyService(new CompliancePolicyRepository(context), audit, new OutreachMarketService(new OutreachMarketRepository(context)));
        return new OutreachMessageService(messages, prospects, new ProspectCampaignRepository(context), checks, eligibility, suppression, policies,
            new DeliveryFailureRuleRepository(context), audit);
    }

    private async Task<Setup> SeedAsync(bool approvePolicy = true)
    {
        var business = Convert.ToInt32(await _fixture.ScalarAsync(
            $"INSERT INTO [portal].[Business] ([Name]) VALUES (N'Retry all test {Guid.NewGuid():N}'); SELECT CAST(SCOPE_IDENTITY() AS INT);"));
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var context = _fixture.CreateContext();
        var profileId = await new OutreachProfileRepository(context).InsertAsync(new OutreachProfile
        {
            BusinessId = business,
            ProfileName = "Retry " + suffix,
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
            VALUES ({business}, N'Retry {suffix}', 2, 2, {senderId}, {profileId}, 'UK', 0);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        if (approvePolicy)
        {
            var policies = new CompliancePolicyRepository(context);
            var policyId = await policies.InsertDraftAsync(business, "UK", "test", null);
            Assert.True((await policies.ApproveAsync(policyId, business, "admin-1")).IsApproved);
        }

        return new Setup(business, campaignId, senderId, profileId);
    }

    /// <summary>An eligible prospect with one email that went Approved, Queued, Sending and then Failed on the given rule.</summary>
    private async Task<int> InsertFailedAsync(Setup setup, string email, int ruleId)
    {
        var (messages, id) = await InsertSendingAsync(setup, email);
        Assert.True(await messages.MarkFailedAsync(id, setup.BusinessId, "Failed in test", "451 temporary", ruleId));
        return id;
    }

    private async Task<int> InsertUnknownAsync(Setup setup, string email)
    {
        var (messages, id) = await InsertSendingAsync(setup, email);
        Assert.True(await messages.MarkUnknownAsync(id, setup.BusinessId, "connection lost after data"));
        return id;
    }

    private async Task<(OutreachMessageRepository Messages, int Id)> InsertSendingAsync(Setup setup, string email)
    {
        var prospectId = Convert.ToInt32(await _fixture.ScalarAsync($@"
            INSERT INTO [sales].[Prospect] ([BusinessId], [ProspectCampaignId], [Name], [Email], [NormalizedEmail], [ResearchSourceUrl], [Status])
            VALUES ({setup.BusinessId}, {setup.CampaignId}, N'Prospect {email}', N'{email}', N'{email}', N'https://source.example/about', 2);
            SELECT CAST(SCOPE_IDENTITY() AS INT);"));

        var context = _fixture.CreateContext();
        var eligibility = new ProspectEligibilityRepository(context);
        await eligibility.UpsertImportFieldsAsync(setup.BusinessId, prospectId, "limited company", "https://registry.example/company");
        Assert.True(await eligibility.SetVerifiedAsync(setup.BusinessId, prospectId, OperatorId, "https://source.example/contact"));

        var messages = new OutreachMessageRepository(context);
        var message = new OutreachMessage
        {
            BusinessId = setup.BusinessId,
            ProspectCampaignId = setup.CampaignId,
            ProspectId = prospectId,
            MessageSequence = 1,
            SenderAccountId = setup.SenderId,
            OutreachProfileId = setup.ProfileId,
            RecipientAddress = email,
            Subject = "Speaker coordination",
            Body = CleanBody,
            OptOutToken = OptOutTokenGenerator.NewToken()
        };
        var id = await messages.InsertAsync(message);
        Assert.True(await messages.ApproveAsync(id, setup.BusinessId, OutreachTextRules.ComputeContentHash(message.Subject, message.Body),
            OperatorId, ApprovalKind.Manual, null, null));
        Assert.True(await messages.PromoteToQueuedAsync(id, setup.BusinessId, DateTime.UtcNow.AddSeconds(-1)));
        Assert.True(await messages.ClaimAsync(id, setup.BusinessId, DateTime.UtcNow, null, false));
        return (messages, id);
    }
}

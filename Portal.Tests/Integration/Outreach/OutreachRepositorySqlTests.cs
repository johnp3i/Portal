using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;
using Portal.Infrastructure.Repositories.Sales;
using Xunit;

namespace Portal.Tests.Integration.Outreach;

/// <summary>
/// Runs the outreach repositories against real SQL Server (migrations 235 to 237 on a throwaway
/// database) for the operations where a SQL mistake would send twice, leak quota or move a
/// terminal message: Dispatch_Key uniqueness, the claim with quota, terminal-state protection,
/// RowVersion, policy supersede, suppression matching, the account lease and restart recovery.
/// Skips when PORTAL_TEST_SQL_CONNECTION does not reach a server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(OutreachSqlCollection.Name)]
public class OutreachRepositorySqlTests
{
    private const int BusinessId = OutreachSqlFixture.BusinessId;
    private const int CampaignId = OutreachSqlFixture.CampaignId;

    private readonly OutreachSqlFixture _fixture;

    public OutreachRepositorySqlTests(OutreachSqlFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task Insert_SecondRealMessageForSameDispatchKey_ThrowsTypedException_DryRunAllowed()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var prospectId = await _fixture.InsertProspectAsync("info@dispatch.example");

        await messages.InsertAsync(NewMessage(prospectId, null));

        var duplicate = await Assert.ThrowsAsync<DuplicateDispatchKeyException>(
            () => messages.InsertAsync(NewMessage(prospectId, null)));
        Assert.Equal(prospectId, duplicate.ProspectId);

        var dryRun = NewMessage(prospectId, null);
        dryRun.IsDryRun = true;
        dryRun.RecipientAddress = "test@internal.example";
        Assert.True(await messages.InsertAsync(dryRun) > 0);
    }

    [SkippableFact]
    public async Task ClaimCycle_ReservesQuotaOnce_SecondClaimFails_FailedReleasesQuota()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var quota = new OutreachQuotaRepository(context);
        var senderId = await InsertSenderAsync(context);
        var prospectId = await _fixture.InsertProspectAsync("info@claim.example");
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(now);

        var messageId = await messages.InsertAsync(NewMessage(prospectId, senderId));
        Assert.True(await messages.ApproveAsync(messageId, BusinessId, new string('a', 64), "user-1", ApprovalKind.Manual, 1, null));
        Assert.True(await messages.PromoteToQueuedAsync(messageId, BusinessId, now));

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var picked = await messages.PickNextDueAsync(BusinessId, senderId, now.AddSeconds(1));
            Assert.NotNull(picked);
            Assert.Equal(messageId, picked!.Id);
            Assert.True(await quota.TryReserveAsync(senderId, CampaignId, today, 10, 10));
            Assert.True(await messages.ClaimAsync(messageId, BusinessId, now, today, hasQuotaReserved: true));
            await transaction.CommitAsync();
        }

        Assert.False(await messages.ClaimAsync(messageId, BusinessId, now, today, hasQuotaReserved: true));
        Assert.Equal(1, await quota.GetSenderUsedAsync(senderId, today));

        Assert.True(await messages.MarkFailedAsync(messageId, BusinessId, "rejected", "550 5.1.1 user unknown", null));
        Assert.Equal(0, await quota.GetSenderUsedAsync(senderId, today));

        var failed = await messages.GetByIdAsync(messageId, BusinessId);
        Assert.Equal(OutreachMessageStatus.Failed, failed!.Status);
        Assert.False(failed.HasQuotaReserved);
        Assert.Equal(1, failed.AttemptCount);
    }

    [SkippableFact]
    public async Task TryReserve_RespectsAccountAndCampaignLimits_WithoutPartialReservation()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var quota = new OutreachQuotaRepository(context);
        var senderId = await InsertSenderAsync(context);
        var day = new DateOnly(2030, 1, 15);

        Assert.True(await quota.TryReserveAsync(senderId, CampaignId, day, accountLimit: 1, campaignLimit: 10));
        Assert.False(await quota.TryReserveAsync(senderId, CampaignId, day, accountLimit: 1, campaignLimit: 10));
        Assert.Equal(1, await quota.GetSenderUsedAsync(senderId, day));

        // Campaign limit reached: the account unit taken first must be given back.
        var otherSenderId = await InsertSenderAsync(context);
        var campaignUsedBefore = await quota.GetCampaignUsedAsync(CampaignId, day);
        Assert.False(await quota.TryReserveAsync(otherSenderId, CampaignId, day, accountLimit: 10, campaignLimit: campaignUsedBefore));
        Assert.Equal(0, await quota.GetSenderUsedAsync(otherSenderId, day));
        Assert.Equal(campaignUsedBefore, await quota.GetCampaignUsedAsync(CampaignId, day));
    }

    [SkippableFact]
    public async Task TerminalMessages_AreNotTouchedByCancelOrEdit_AndQueuedCancelReleasesQuota()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var quota = new OutreachQuotaRepository(context);
        var senderId = await InsertSenderAsync(context);
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(now);

        // Accepted message
        var acceptedId = await QueueAndClaimAsync(context, senderId, "info@accepted.example", now, today);
        Assert.True(await messages.MarkAcceptedAsync(acceptedId, BusinessId, now, "<id@pro.example>", "250 OK"));

        // Queued message holding a reservation after a scheduled retry
        var retriedId = await QueueAndClaimAsync(context, senderId, "info@retried.example", now, today);
        Assert.True(await messages.ReturnToQueuedAsync(retriedId, BusinessId, now.AddMinutes(15), "421 try later"));
        Assert.Equal(2, await quota.GetSenderUsedAsync(senderId, today));

        var cancelled = await messages.CancelUnsentForSenderAsync(BusinessId, senderId, "sender paused");
        Assert.Equal(1, cancelled);
        Assert.Equal(1, await quota.GetSenderUsedAsync(senderId, today));

        var accepted = await messages.GetByIdAsync(acceptedId, BusinessId);
        Assert.Equal(OutreachMessageStatus.Accepted, accepted!.Status);
        Assert.False(await messages.UpdateContentAsync(acceptedId, BusinessId, "New subject", "New body", accepted.RowVersion));
        Assert.Equal(OutreachMessageStatus.Accepted, (await messages.GetByIdAsync(acceptedId, BusinessId))!.Status);

        var retried = await messages.GetByIdAsync(retriedId, BusinessId);
        Assert.Equal(OutreachMessageStatus.Cancelled, retried!.Status);
        Assert.False(retried.HasQuotaReserved);
    }

    [SkippableFact]
    public async Task UpdateContent_WithStaleRowVersion_IsRejected_AndEditClearsApproval()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var prospectId = await _fixture.InsertProspectAsync("info@rowversion.example");

        var messageId = await messages.InsertAsync(NewMessage(prospectId, null));
        var loaded = await messages.GetByIdAsync(messageId, BusinessId);
        Assert.True(await messages.ApproveAsync(messageId, BusinessId, new string('b', 64), "user-1", ApprovalKind.Manual, null, loaded!.RowVersion));

        // The approval changed the row, so the version loaded before it is stale.
        Assert.False(await messages.UpdateContentAsync(messageId, BusinessId, "Edited", "Edited body", loaded.RowVersion));

        var current = await messages.GetByIdAsync(messageId, BusinessId);
        Assert.Equal(OutreachMessageStatus.Approved, current!.Status);
        Assert.True(await messages.UpdateContentAsync(messageId, BusinessId, "Edited", "Edited body", current.RowVersion));

        var edited = await messages.GetByIdAsync(messageId, BusinessId);
        Assert.Equal(OutreachMessageStatus.Draft, edited!.Status);
        Assert.True(edited.IsManuallyEdited);
        Assert.Null(edited.ApprovedContentHash);
        Assert.Null(edited.ApprovedByUserId);
    }

    [SkippableFact]
    public async Task CompliancePolicy_ApprovingNewVersion_SupersedesPrevious()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var policies = new CompliancePolicyRepository(context);

        var first = await policies.InsertDraftAsync(BusinessId, "FR", "LIA v1", null);
        var second = await policies.InsertDraftAsync(BusinessId, "FR", "LIA v2", null);

        var firstApproval = await policies.ApproveAsync(first, BusinessId, "admin-1");
        Assert.True(firstApproval.IsApproved);
        Assert.Null(firstApproval.SupersededPolicyId);

        var secondApproval = await policies.ApproveAsync(second, BusinessId, "admin-1");
        Assert.True(secondApproval.IsApproved);
        Assert.Equal(first, secondApproval.SupersededPolicyId);

        Assert.Equal(CompliancePolicyStatus.Superseded, (await policies.GetByIdAsync(first, BusinessId))!.Status);
        Assert.Equal(second, (await policies.GetApprovedAsync(BusinessId, "FR"))!.Id);
        Assert.Equal(2, (await policies.GetByIdAsync(second, BusinessId))!.VersionNumber);

        // The seeded UK policy stays a Draft and nothing approves it.
        Assert.Null(await policies.GetApprovedAsync(BusinessId, "UK"));
    }

    [SkippableFact]
    public async Task Suppression_DomainMatchesExactDomainOnly_AndInsertIsIdempotent()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var suppressions = new SuppressionRepository(context);

        var entry = new Suppression
        {
            BusinessId = BusinessId, KeyType = SuppressionKeyType.Domain, KeyValue = "blocked.example",
            Source = SuppressionSource.Manual, Reason = "test"
        };
        var created = await suppressions.InsertIfMissingAsync(entry);
        var again = await suppressions.InsertIfMissingAsync(entry);
        Assert.True(created.IsCreated);
        Assert.False(again.IsCreated);
        Assert.Equal(created.SuppressionId, again.SuppressionId);

        Assert.Single(await suppressions.FindMatchesAsync(BusinessId, "anyone@blocked.example"));
        Assert.Empty(await suppressions.FindMatchesAsync(BusinessId, "anyone@sub.blocked.example"));
        Assert.Empty(await suppressions.FindMatchesAsync(2, "anyone@blocked.example"));
    }

    [SkippableFact]
    public async Task Lease_IsExclusiveUntilReleasedOrExpired()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var senders = new SenderAccountRepository(context);
        var senderId = await InsertSenderAsync(context);
        var now = DateTime.UtcNow;

        Assert.True(await senders.TryAcquireLeaseAsync(senderId, BusinessId, "instance-a", now, now.AddMinutes(5)));
        Assert.False(await senders.TryAcquireLeaseAsync(senderId, BusinessId, "instance-b", now, now.AddMinutes(5)));
        Assert.True(await senders.TryAcquireLeaseAsync(senderId, BusinessId, "instance-a", now, now.AddMinutes(5)));

        // Expired lease can be taken over.
        Assert.True(await senders.TryAcquireLeaseAsync(senderId, BusinessId, "instance-b", now.AddMinutes(6), now.AddMinutes(11)));

        await senders.ReleaseLeaseAsync(senderId, BusinessId, "instance-b");
        Assert.True(await senders.TryAcquireLeaseAsync(senderId, BusinessId, "instance-a", now, now.AddMinutes(5)));
    }

    [SkippableFact]
    public async Task RestartRecovery_MovesOnlyMessagesClaimedBeforeStart_ToUnknown()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var senderId = await InsertSenderAsync(context);
        var claimedAt = new DateTime(2030, 2, 1, 9, 0, 0, DateTimeKind.Utc);
        var day = DateOnly.FromDateTime(claimedAt);

        var interruptedId = await QueueAndClaimAsync(context, senderId, "info@restart.example", claimedAt, day);

        var recovered = await messages.RecoverInterruptedSendingAsync(claimedAt.AddMinutes(1));
        Assert.Contains(recovered, message => message.Id == interruptedId);

        var interrupted = await messages.GetByIdAsync(interruptedId, BusinessId);
        Assert.Equal(OutreachMessageStatus.Unknown, interrupted!.Status);
        Assert.Equal("restart", interrupted.StatusReason);
        Assert.True(await messages.HasUnknownForProspectAsync(BusinessId, interrupted.ProspectId));

        Assert.True(await messages.ResolveUnknownAsync(interruptedId, BusinessId, UnknownResolution.ConfirmedNotSent, "user-1", DateTime.UtcNow));
        Assert.Equal(OutreachMessageStatus.Failed, (await messages.GetByIdAsync(interruptedId, BusinessId))!.Status);
    }

    [SkippableFact]
    public async Task ProspectLookups_FindRecipientAndCompanyDuplicates()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var prospects = new ProspectRepository(context);
        var first = await _fixture.InsertProspectAsync("Sales@Duplicate.example");
        var second = await _fixture.InsertProspectAsync("info@duplicate.example");

        var sameAddress = await prospects.FindByNormalizedEmailAsync(BusinessId, "sales@duplicate.example");
        Assert.Contains(sameAddress, pair => pair.ProspectId == first);
        Assert.Empty(await prospects.FindByNormalizedEmailAsync(BusinessId, "sales@duplicate.example", excludeProspectId: first));

        var sameDomain = await prospects.FindByEmailDomainAsync(BusinessId, "duplicate.example", "sales@duplicate.example");
        Assert.Contains(sameDomain, pair => pair.ProspectId == second);
        Assert.DoesNotContain(sameDomain, pair => pair.ProspectId == first);
    }

    [SkippableFact]
    public async Task Approve_WithoutApprovedPolicy_StoresNoPolicyVersion()
    {
        Skip.IfNot(_fixture.IsAvailable, _fixture.UnavailableReason);
        await using var context = _fixture.CreateContext();
        var messages = new OutreachMessageRepository(context);
        var policies = new CompliancePolicyRepository(context);
        var prospectId = await _fixture.InsertProspectAsync("info@nopolicy.example");

        // Migration 237 seeds the UK policy as a Draft; approval still works (R32.6), as
        // OutreachMessageService.ApproveAsync passes the approved policy version or none.
        var policy = await policies.GetApprovedAsync(BusinessId, "UK");
        Assert.Null(policy);

        var messageId = await messages.InsertAsync(NewMessage(prospectId, null));
        Assert.True(await messages.ApproveAsync(messageId, BusinessId, new string('e', 64), "user-1",
            ApprovalKind.Manual, policy?.VersionNumber, null));

        var approved = await messages.GetByIdAsync(messageId, BusinessId);
        Assert.Equal(OutreachMessageStatus.Approved, approved!.Status);
        Assert.Null(approved.ApprovedPolicyVersion);
        Assert.Equal(ApprovalKind.Manual, approved.ApprovalKind);
    }

    // ------------------------------------------------------------------ helpers

    private static OutreachMessage NewMessage(int prospectId, int? senderAccountId) => new()
    {
        BusinessId = BusinessId,
        ProspectCampaignId = CampaignId,
        ProspectId = prospectId,
        MessageSequence = 1,
        SenderAccountId = senderAccountId,
        RecipientAddress = "info@prospect.example",
        Subject = "Subject",
        Body = "Body",
        OptOutToken = Guid.NewGuid().ToString("N")
    };

    private async Task<int> QueueAndClaimAsync(Portal.Infrastructure.Data.PortalDbContext context, int senderId,
        string email, DateTime now, DateOnly day)
    {
        var messages = new OutreachMessageRepository(context);
        var quota = new OutreachQuotaRepository(context);
        var prospectId = await _fixture.InsertProspectAsync(email);
        var message = NewMessage(prospectId, senderId);
        message.RecipientAddress = email;

        var id = await messages.InsertAsync(message);
        Assert.True(await messages.ApproveAsync(id, BusinessId, new string('c', 64), "user-1", ApprovalKind.Manual, 1, null));
        Assert.True(await messages.PromoteToQueuedAsync(id, BusinessId, now));
        Assert.True(await quota.TryReserveAsync(senderId, CampaignId, day, 10, 10));
        Assert.True(await messages.ClaimAsync(id, BusinessId, now, day, hasQuotaReserved: true));
        return id;
    }

    private static async Task<int> InsertSenderAsync(Portal.Infrastructure.Data.PortalDbContext context)
    {
        var senders = new SenderAccountRepository(context);
        return await senders.InsertAsync(new SenderAccount
        {
            BusinessId = BusinessId,
            Host = "mail.example.test",
            Port = 465,
            SecurityMode = SmtpSecurityMode.SslOnConnect,
            Username = "sender@pro.example",
            PasswordCipher = "cipher-not-a-secret",
            FromAddress = "sender@pro.example",
            DisplayName = "Sender",
            DailyCap = 10,
            SendDaysMask = 31,
            SendWindowStartLocal = new TimeOnly(9, 0),
            SendWindowEndLocal = new TimeOnly(17, 0),
            TimeZoneId = "Europe/London",
            Signature = "John"
        });
    }
}

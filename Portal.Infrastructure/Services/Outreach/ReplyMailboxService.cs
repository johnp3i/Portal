using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Editable reply mailbox fields. A null or empty Password keeps the stored one (Separate mailbox only).</summary>
public record ReplyMailboxInput
{
    public ReplyMailboxMode Mode { get; init; }
    public string? ImapHost { get; init; }
    public int ImapPort { get; init; }
    public SmtpSecurityMode SecurityMode { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? ReplyAddress { get; init; }
    public bool IsBounceAddress { get; init; }
    public string? FolderName { get; init; }
}

/// <summary>
/// Reply mailbox rules (R34.1 to R34.8): mode validation, a write-only password under its own protector
/// purpose, any change back to Pending approval, a read-only connection test and Super Admin approval that
/// needs a passing test after the last change. Same as the sender reuses the sender's username and password.
/// </summary>
public class ReplyMailboxService
{
    public const int MaxFolderNameLength = 100;
    private const string AuditEntity = "ReplyMailbox";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    private readonly ReplyMailboxRepository _repository;
    private readonly SenderAccountRepository _senderRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly IReplyMailboxPasswordProtector _replyProtector;
    private readonly ISenderPasswordProtector _senderProtector;
    private readonly IImapConnectionTester _connectionTester;
    private readonly IOutreachAdminAlert _adminAlert;

    public ReplyMailboxService(
        ReplyMailboxRepository repository,
        SenderAccountRepository senderRepository,
        AuditEntryRepository auditRepository,
        IReplyMailboxPasswordProtector replyProtector,
        ISenderPasswordProtector senderProtector,
        IImapConnectionTester connectionTester,
        IOutreachAdminAlert adminAlert)
    {
        _repository = repository;
        _senderRepository = senderRepository;
        _auditRepository = auditRepository;
        _replyProtector = replyProtector;
        _senderProtector = senderProtector;
        _connectionTester = connectionTester;
        _adminAlert = adminAlert;
    }

    public Task<ReplyMailbox?> GetForSenderAsync(int businessId, int senderAccountId) =>
        _repository.GetBySenderAsync(businessId, senderAccountId);

    public Task<List<ReplyMailbox>> GetAllAsync(int businessId) => _repository.GetAllForBusinessAsync(businessId);

    /// <summary>True when the test passed after the last change of the settings (the approval precondition, R34.7).</summary>
    public static bool IsTestPassedAfterLastChange(ReplyMailbox mailbox) =>
        mailbox.LastTestAtUtc.HasValue
        && mailbox.LastTestResult != null
        && mailbox.LastTestResult.StartsWith("Passed", StringComparison.Ordinal)
        && (!mailbox.UpdatedAtUtc.HasValue || mailbox.LastTestAtUtc.Value >= mailbox.UpdatedAtUtc.Value);

    /// <summary>
    /// True when the Reply-To and the envelope sender of the sender's emails must use this mailbox: only a
    /// Separate mailbox that a Super Admin approved (R34.4, R34.5).
    /// </summary>
    public static bool IsReplyAddressActive(ReplyMailbox? mailbox) =>
        mailbox is { Mode: ReplyMailboxMode.Separate, Status: ReplyMailboxStatus.Approved }
        && !string.IsNullOrEmpty(mailbox.ReplyAddress);

    /// <summary>Creates or updates the configuration. Every save puts the mailbox back to Pending approval.</summary>
    public async Task<ServiceResult> SaveAsync(int businessId, int senderAccountId, ReplyMailboxInput input, string actorUserId)
    {
        try
        {
            var sender = await _senderRepository.GetByIdAsync(senderAccountId, businessId);
            if (sender == null)
                return ServiceResult.Fail("Sender account not found.");

            var current = await _repository.GetBySenderAsync(businessId, senderAccountId);

            var errors = Validate(input, hasStoredPassword: !string.IsNullOrEmpty(current?.PasswordCipher));
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            var entity = ToEntity(businessId, senderAccountId, input);
            var newCipher = input.Mode == ReplyMailboxMode.Separate && !string.IsNullOrEmpty(input.Password)
                ? _replyProtector.Protect(input.Password)
                : null;

            int id;
            if (current == null)
            {
                entity.PasswordCipher = newCipher;
                id = await _repository.InsertAsync(entity);
                await AuditAsync(businessId, id, "Created", actorUserId, "Reply mailbox configured: " + Describe(entity) + ". Pending approval.");
                return ServiceResult.Ok(id);
            }

            entity.Id = current.Id;
            if (!await _repository.UpdateSettingsAsync(entity, newCipher))
                return ServiceResult.Fail("Reply mailbox not found.");

            var detail = "Reply mailbox changed: " + Describe(entity) + (newCipher != null ? "; password replaced" : string.Empty) + ". Approval required again.";
            await AuditAsync(businessId, current.Id, "Changed", actorUserId, detail);
            return ServiceResult.Ok(current.Id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Connects read-only within 30 seconds and stores the result (R34.6).</summary>
    public async Task<ServiceResult> TestConnectionAsync(int businessId, int senderAccountId)
    {
        try
        {
            var mailbox = await _repository.GetBySenderAsync(businessId, senderAccountId);
            if (mailbox == null || mailbox.Mode == ReplyMailboxMode.None)
                return ServiceResult.Fail("There is no reply mailbox to test. Choose a mode and save first.");

            if (!TryGetCredentials(mailbox, await _senderRepository.GetByIdAsync(senderAccountId, businessId), out var username, out var password))
            {
                await HandleDecryptionFailureAsync(businessId, mailbox);
                return ServiceResult.Fail("The stored password could not be decrypted. Please re-enter the password.");
            }

            using var timeout = new CancellationTokenSource(TestTimeout);
            SmtpConnectionTestResult result;
            try
            {
                result = await _connectionTester.TestAsync(mailbox.ImapHost!, mailbox.ImapPort!.Value, mailbox.SecurityMode!.Value,
                    username, password, mailbox.FolderName, timeout.Token);
            }
            catch (OperationCanceledException ex)
            {
                result = new SmtpConnectionTestResult(false, SmtpTestFailureKind.Timeout, "The test did not complete within 30 seconds.");
            }

            var stored = (result.IsSuccess ? "Passed: " : "Failed: ") + (SmtpOutcomeClassifier.Redact(result.Message) ?? string.Empty);
            await _repository.RecordTestResultAsync(businessId, mailbox.Id, stored);

            return result.IsSuccess ? ServiceResult.Ok(mailbox.Id) : ServiceResult.Fail(stored);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Super Admin approves a Pending approval mailbox that passed a test after its last change (R34.7).</summary>
    public async Task<ServiceResult> ApproveAsync(int businessId, int senderAccountId, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can approve a reply mailbox.");

            var mailbox = await _repository.GetBySenderAsync(businessId, senderAccountId);
            if (mailbox == null || mailbox.Mode == ReplyMailboxMode.None)
                return ServiceResult.Fail("There is no reply mailbox to approve.");
            if (mailbox.Status != ReplyMailboxStatus.PendingApproval)
                return ServiceResult.Fail("Only a reply mailbox pending approval can be approved.");
            if (!IsTestPassedAfterLastChange(mailbox))
                return ServiceResult.Fail("Run a successful Test connection with the current settings before approving this reply mailbox.");

            if (!await _repository.ApproveAsync(businessId, mailbox.Id, actorUserId))
                return ServiceResult.Fail("The reply mailbox changed in the meantime. Please reload and try again.");

            await AuditAsync(businessId, mailbox.Id, "Approved", actorUserId, "Reply mailbox approved: " + Describe(mailbox) + ".");
            return ServiceResult.Ok(mailbox.Id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Sets the mailbox Failing with a safe detail and alerts administrators. Used by the connection test
    /// and by the inbox reader when the stored password cannot be decrypted.
    /// </summary>
    public async Task HandleDecryptionFailureAsync(int businessId, ReplyMailbox mailbox)
    {
        try
        {
            const string detail = "The stored password could not be decrypted. Re-enter the password.";
            await _repository.SetFailingAsync(businessId, mailbox.Id, detail);
            await AuditAsync(businessId, mailbox.Id, "DecryptionFailed", "system", detail);
            await _adminAlert.RaiseAsync($"replymailbox-decrypt:{mailbox.Id}",
                $"The reply mailbox of sender account {mailbox.SenderAccountId} is Failing: its password could not be decrypted. Replies are not read until the password is re-entered and the mailbox approved again.",
                businessId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>The username and the decrypted password the IMAP client signs in with, by mode.</summary>
    public bool TryGetCredentials(ReplyMailbox mailbox, SenderAccount? sender, out string username, out string password)
    {
        username = string.Empty;
        password = string.Empty;

        if (mailbox.Mode == ReplyMailboxMode.SameAsSender)
        {
            if (sender == null || !_senderProtector.TryUnprotect(sender.PasswordCipher, out password))
                return false;
            username = sender.Username;
            return true;
        }

        if (mailbox.Mode == ReplyMailboxMode.Separate)
        {
            if (!_replyProtector.TryUnprotect(mailbox.PasswordCipher, out password))
                return false;
            username = mailbox.Username ?? string.Empty;
            return true;
        }

        return false;
    }

    // ------------------------------------------------------------------ validation

    /// <summary>All validation messages for a save (R34.1 to R34.3). Empty means valid.</summary>
    public static List<string> Validate(ReplyMailboxInput input, bool hasStoredPassword)
    {
        var errors = new List<string>();

        if (!Enum.IsDefined(input.Mode))
        {
            errors.Add("Choose a reply mailbox mode.");
            return errors;
        }

        if (input.Mode == ReplyMailboxMode.None)
            return errors;

        var host = input.ImapHost?.Trim();
        if (string.IsNullOrEmpty(host) || host.Length > 255)
            errors.Add("IMAP host must be 1 to 255 characters.");

        if (input.ImapPort is < 1 or > 65535)
            errors.Add("IMAP port must be between 1 and 65535.");

        if (!Enum.IsDefined(input.SecurityMode))
            errors.Add("Security mode must be SSL on connect or STARTTLS.");

        var folder = input.FolderName?.Trim();
        if (string.IsNullOrEmpty(folder) || folder.Length > MaxFolderNameLength || folder.Any(char.IsControl))
            errors.Add($"Folder must be 1 to {MaxFolderNameLength} characters.");

        if (input.Mode == ReplyMailboxMode.Separate)
        {
            var username = input.Username?.Trim();
            if (string.IsNullOrEmpty(username) || username.Length > 255)
                errors.Add("Username must be 1 to 255 characters.");

            if (string.IsNullOrEmpty(input.Password) && !hasStoredPassword)
                errors.Add("Enter the mailbox password.");

            if (!EmailAddressHelper.IsValidFormat(input.ReplyAddress))
                errors.Add("Reply address must be a valid email address of at most 254 characters.");
        }

        return errors;
    }

    private static ReplyMailbox ToEntity(int businessId, int senderAccountId, ReplyMailboxInput input)
    {
        var entity = new ReplyMailbox
        {
            BusinessId = businessId,
            SenderAccountId = senderAccountId,
            Mode = input.Mode,
            FolderName = "INBOX"
        };

        if (input.Mode == ReplyMailboxMode.None)
            return entity;

        entity.ImapHost = input.ImapHost!.Trim();
        entity.ImapPort = input.ImapPort;
        entity.SecurityMode = input.SecurityMode;
        entity.FolderName = input.FolderName!.Trim();

        if (input.Mode == ReplyMailboxMode.Separate)
        {
            entity.Username = input.Username!.Trim();
            entity.ReplyAddress = EmailAddressHelper.Normalize(input.ReplyAddress);
            entity.IsBounceAddress = input.IsBounceAddress;
        }

        return entity;
    }

    /// <summary>A password-free description for the audit trail.</summary>
    private static string Describe(ReplyMailbox mailbox) =>
        mailbox.Mode == ReplyMailboxMode.None
            ? "mode None"
            : $"mode {mailbox.Mode}, {mailbox.ImapHost}:{mailbox.ImapPort}/{mailbox.SecurityMode}, folder {mailbox.FolderName}"
              + (mailbox.Mode == ReplyMailboxMode.Separate
                  ? $", reply address {mailbox.ReplyAddress}, bounce address {(mailbox.IsBounceAddress ? "yes" : "no")}"
                  : string.Empty);

    private Task<int> AuditAsync(int businessId, int replyMailboxId, string action, string actorUserId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = replyMailboxId,
            ActionType = action,
            ActedByUserId = actorUserId,
            Detail = detail
        });
}

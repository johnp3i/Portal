using Portal.Infrastructure.Constants;
using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Models;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>Editable Sender_Account fields. A null or empty Password keeps the stored one (R3.3).</summary>
public record SenderAccountInput
{
    public string? Host { get; init; }
    public int Port { get; init; }
    public SmtpSecurityMode SecurityMode { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? FromAddress { get; init; }
    public string? DisplayName { get; init; }
    public string? ReplyToAddress { get; init; }
    public int DailyCap { get; init; }
    public byte SendDaysMask { get; init; }
    public TimeOnly SendWindowStartLocal { get; init; }
    public TimeOnly SendWindowEndLocal { get; init; }
    public string? TimeZoneId { get; init; }
    public string? Signature { get; init; }
}

/// <summary>
/// Sender_Account rules (R2, R3, R17, R24.9): validation, approval, approval reset on connection
/// edits, pause and resume with reasons, connection test, decryption failure handling and the
/// audit of cap, window and timezone changes. Passwords are encrypted here and never returned.
/// </summary>
public class SenderAccountService
{
    public const int MaxReasonLength = 500;
    public const int MaxSignatureLength = 500;
    private const string AuditEntity = "SenderAccount";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    private readonly SenderAccountRepository _senderRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly ReadinessItemRepository _readinessRepository;
    private readonly BusinessEnhancedModuleRepository _grantRepository;
    private readonly AuditEntryRepository _auditRepository;
    private readonly ISenderPasswordProtector _passwordProtector;
    private readonly ISmtpConnectionTester _connectionTester;
    private readonly IOutreachAdminAlert _adminAlert;
    private readonly PlatformMailIdentity _platformMail;
    private readonly OutreachTransaction _transaction;
    private readonly OutreachOptions _options;

    public SenderAccountService(
        SenderAccountRepository senderRepository,
        OutreachMessageRepository messageRepository,
        ReadinessItemRepository readinessRepository,
        BusinessEnhancedModuleRepository grantRepository,
        AuditEntryRepository auditRepository,
        ISenderPasswordProtector passwordProtector,
        ISmtpConnectionTester connectionTester,
        IOutreachAdminAlert adminAlert,
        PlatformMailIdentity platformMail,
        OutreachTransaction transaction,
        OutreachOptions options)
    {
        _transaction = transaction;
        _senderRepository = senderRepository;
        _messageRepository = messageRepository;
        _readinessRepository = readinessRepository;
        _grantRepository = grantRepository;
        _auditRepository = auditRepository;
        _passwordProtector = passwordProtector;
        _connectionTester = connectionTester;
        _adminAlert = adminAlert;
        _platformMail = platformMail;
        _options = options;
    }

    public Task<List<SenderAccount>> GetAllAsync(int businessId) => _senderRepository.GetAllForBusinessAsync(businessId);

    public Task<SenderAccount?> GetAsync(int businessId, int id) => _senderRepository.GetByIdAsync(id, businessId);

    /// <summary>Creates the account in Pending approval (R2.5). A password is required on create.</summary>
    public async Task<ServiceResult> CreateAsync(int businessId, SenderAccountInput input, string actorUserId)
    {
        try
        {
            var errors = await ValidateAsync(businessId, input, isCreate: true);
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            if (await _senderRepository.CountActiveOrPendingAsync(businessId) >= _options.MaxActiveAccountsPerBusiness)
                return ServiceResult.Fail($"A business can have at most {_options.MaxActiveAccountsPerBusiness} active or pending sender accounts.");

            var entity = ToEntity(businessId, input);
            entity.PasswordCipher = _passwordProtector.Protect(input.Password!);

            var id = await _senderRepository.InsertAsync(entity);
            await AuditAsync(businessId, id, "Created", actorUserId, $"Sender {entity.FromAddress} created, pending approval.");
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Saves an edit. Connection changes reset approval (R2.14) and clear the mail authentication
    /// item (R24.9); a Signature change revokes the approvals of unsent messages (R2.18); cap,
    /// window and timezone changes are audited with old and new values (R2.17).
    /// </summary>
    public async Task<ServiceResult> UpdateAsync(int businessId, int id, SenderAccountInput input, string actorUserId)
    {
        try
        {
            var current = await _senderRepository.GetByIdAsync(id, businessId);
            if (current == null)
                return ServiceResult.Fail("Sender account not found.");

            var errors = await ValidateAsync(businessId, input, isCreate: false);
            if (errors.Count > 0)
                return ServiceResult.Fail(string.Join(" ", errors));

            var updated = ToEntity(businessId, input);
            updated.Id = id;
            var newCipher = string.IsNullOrEmpty(input.Password) ? null : _passwordProtector.Protect(input.Password);

            var result = await _senderRepository.UpdateSettingsAsync(updated, newCipher);
            if (!result.IsUpdated)
                return ServiceResult.Fail("Sender account not found.");

            var changes = DescribeAuditedChanges(current, updated);
            if (changes.Count > 0)
                await AuditAsync(businessId, id, "SettingsChanged", actorUserId, string.Join("; ", changes));

            if (result.IsApprovalReset)
                await AuditAsync(businessId, id, "ApprovalReset", actorUserId, "Connection settings changed; approval required again.");

            if (IsMailAuthenticationAffected(current, updated))
                await _readinessRepository.ClearSenderItemAsync(businessId, id, ReadinessItemKey.MailAuthentication, null, "settings changed");

            if (!string.Equals((current.Signature ?? string.Empty).Trim(), (updated.Signature ?? string.Empty).Trim(), StringComparison.Ordinal))
            {
                var revoked = await _messageRepository.RevokeApprovalsForSenderAsync(businessId, id, "Signature changed");
                await AuditAsync(businessId, id, "SignatureChanged", actorUserId, $"Signature changed; {revoked} approval(s) revoked.");
            }

            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Super_Admin approves a Pending approval account (R2.6).</summary>
    public async Task<ServiceResult> ApproveAsync(int businessId, int id, string actorUserId, bool isSuperAdmin)
    {
        try
        {
            if (!isSuperAdmin)
                return ServiceResult.Fail("Only a Super Admin can approve a sender account.");

            var account = await _senderRepository.GetByIdAsync(id, businessId);
            if (account == null)
                return ServiceResult.Fail("Sender account not found.");
            if (account.Status != SenderAccountStatus.PendingApproval)
                return ServiceResult.Fail("Only an account pending approval can be approved.");
            if (string.IsNullOrEmpty(account.PasswordCipher))
                return ServiceResult.Fail("Enter the mailbox password before approving the account.");
            // R2.19: a connection change clears the flag, so the current settings must have passed a test.
            if (!account.IsLastTestPassed)
                return ServiceResult.Fail("Run a successful Test connection with the current settings before approving this account.");

            if (!await _senderRepository.ApproveAsync(id, businessId, actorUserId))
                return ServiceResult.Fail("The account changed in the meantime. Please reload and try again.");

            await AuditAsync(businessId, id, "Approved", actorUserId, "Sender account approved.");
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Pauses with a reason and cancels the unsent messages of the account (R2.15, R17.5).</summary>
    public async Task<ServiceResult> PauseAsync(int businessId, int id, string? reason, string? actorUserId)
    {
        try
        {
            var reasonError = ValidateReason(reason, "pause");
            if (reasonError != null)
                return ServiceResult.Fail(reasonError);

            var trimmed = reason!.Trim();

            // Status, cancellations and audit in one transaction (R25.3, R25.5).
            var paused = await _transaction.RunAsync(async () =>
            {
                if (!await _senderRepository.PauseAsync(id, businessId, trimmed))
                    return false;

                var cancelled = await _messageRepository.CancelUnsentForSenderAsync(businessId, id, "Sender account paused: " + trimmed);
                await AuditAsync(businessId, id, "Paused", actorUserId ?? "system",
                    $"Paused by {(actorUserId == null ? "the dispatcher" : "an operator")}: {trimmed}. {cancelled} unsent message(s) cancelled.");
                return true;
            });

            return paused ? ServiceResult.Ok(id) : ServiceResult.Fail("The account is already paused or does not exist.");
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Resumes a Paused or Failing account with a 1 to 500 character reason and resets the counter (R17.7, R17.8).</summary>
    public async Task<ServiceResult> ResumeAsync(int businessId, int id, string? reason, string actorUserId)
    {
        try
        {
            var reasonError = ValidateReason(reason, "resume");
            if (reasonError != null)
                return ServiceResult.Fail(reasonError);

            var account = await _senderRepository.GetByIdAsync(id, businessId);
            if (account == null)
                return ServiceResult.Fail("Sender account not found.");
            if (account.Status == SenderAccountStatus.Failing && string.IsNullOrEmpty(account.PasswordCipher))
                return ServiceResult.Fail("Re-enter the mailbox password before resuming this account.");
            if (!await IsPlatformHostPermittedAsync(businessId, account))
                return ServiceResult.Fail("The platform mail host is not permitted for this business.");

            if (!await _senderRepository.ResumeAsync(id, businessId))
                return ServiceResult.Fail("Only a paused or failing account that was approved can be resumed.");

            await AuditAsync(businessId, id, "Resumed", actorUserId, "Resumed: " + reason!.Trim());
            return ServiceResult.Ok(id);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Connects, validates the certificate, authenticates and disconnects within 30 seconds, and
    /// stores the result (R3.4 to R3.7). A decryption failure sets Failing and alerts (R3.10).
    /// </summary>
    public async Task<ServiceResult> TestConnectionAsync(int businessId, int id)
    {
        try
        {
            var account = await _senderRepository.GetByIdAsync(id, businessId);
            if (account == null)
                return ServiceResult.Fail("Sender account not found.");

            if (!_passwordProtector.TryUnprotect(account.PasswordCipher, out var password))
            {
                await HandleDecryptionFailureAsync(businessId, account);
                return ServiceResult.Fail("The stored password could not be decrypted. Please re-enter the password.");
            }

            using var timeout = new CancellationTokenSource(TestTimeout);
            SmtpConnectionTestResult result;
            try
            {
                result = await _connectionTester.TestAsync(account.Host, account.Port, account.SecurityMode,
                    account.Username, password, timeout.Token);
            }
            catch (OperationCanceledException ex)
            {
                result = new SmtpConnectionTestResult(false, SmtpTestFailureKind.Timeout, "The test did not complete within 30 seconds.");
            }

            var stored = (result.IsSuccess ? "Passed: " : "Failed: ") + (SmtpOutcomeClassifier.Redact(result.Message) ?? string.Empty);
            await _senderRepository.RecordTestResultAsync(id, businessId, stored, result.IsSuccess);

            return result.IsSuccess ? ServiceResult.Ok(id) : ServiceResult.Fail(stored);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// False only for an account on the platform SMTP host whose business grant does not allow that
    /// host (R1.17, R2.9). Used by resume and by the dispatcher re-check.
    /// </summary>
    public async Task<bool> IsPlatformHostPermittedAsync(int businessId, SenderAccount account)
    {
        try
        {
            if (!_platformMail.IsPlatformHost(account.Host))
                return true;

            var grant = await _grantRepository.GetAsync(businessId, PortalModules.ColdOutreach);
            return grant is { IsPlatformSmtpAllowed: true };
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Sets the account Failing with a safe detail and alerts administrators (R3.10, R31.4).
    /// Used by the connection test and the dispatcher.
    /// </summary>
    public async Task HandleDecryptionFailureAsync(int businessId, SenderAccount account)
    {
        try
        {
            const string detail = "The stored password could not be decrypted. Re-enter the password.";
            await _senderRepository.SetFailingAsync(account.Id, businessId, detail);
            await AuditAsync(businessId, account.Id, "DecryptionFailed", "system", detail);
            await _adminAlert.RaiseAsync($"sender-decrypt:{account.Id}",
                $"Sender account {account.FromAddress} (id {account.Id}) is Failing: its password could not be decrypted. Nothing is sent through it until the password is re-entered.",
                businessId);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    // ------------------------------------------------------------------ validation

    /// <summary>All validation messages for a save (R2.1, R2.3, R2.8, R2.9, R2.11, R2.13, R2.18). Empty means valid.</summary>
    public async Task<List<string>> ValidateAsync(int businessId, SenderAccountInput input, bool isCreate)
    {
        var errors = new List<string>();

        var host = input.Host?.Trim();
        if (string.IsNullOrEmpty(host) || host.Length > 255)
            errors.Add("Host must be 1 to 255 characters.");

        if (input.Port is < 1 or > 65535)
            errors.Add("Port must be between 1 and 65535.");

        if (!Enum.IsDefined(input.SecurityMode))
            errors.Add("Security mode must be SSL on connect or STARTTLS.");

        var username = input.Username?.Trim();
        if (string.IsNullOrEmpty(username) || username.Length > 255)
            errors.Add("Username must be 1 to 255 characters.");

        if (isCreate && string.IsNullOrEmpty(input.Password))
            errors.Add("Enter the mailbox password.");

        if (!EmailAddressHelper.IsValidFormat(input.FromAddress))
            errors.Add("From address must be a valid email address of at most 254 characters.");

        var displayName = input.DisplayName?.Trim();
        if (string.IsNullOrEmpty(displayName) || displayName.Length > 100)
            errors.Add("Display name must be 1 to 100 characters.");

        if (!string.IsNullOrWhiteSpace(input.ReplyToAddress) && !EmailAddressHelper.IsValidFormat(input.ReplyToAddress))
            errors.Add("Reply-to address must be a valid email address of at most 254 characters.");

        if (input.DailyCap < 1 || input.DailyCap > _options.MaxDailyCap)
            errors.Add($"Daily cap must be between 1 and {_options.MaxDailyCap}.");

        if ((input.SendDaysMask & 0b1111111) == 0 || input.SendDaysMask > 0b1111111)
            errors.Add("Select at least one send day.");

        if (input.SendWindowEndLocal <= input.SendWindowStartLocal)
            errors.Add("The send window end must be later than its start.");

        if (!OutreachSchedule.IsValidTimeZone(input.TimeZoneId))
            errors.Add("Time zone must be a valid IANA time zone, for example Europe/London.");

        if (input.Signature is { Length: > MaxSignatureLength })
            errors.Add($"Signature must be at most {MaxSignatureLength} characters.");

        // Platform mail accounts and host are never used for outreach (R2.8, R2.9, R2.10).
        if (!string.IsNullOrEmpty(username) &&
            _platformMail.AccountUsernames.Any(u => string.Equals(u?.Trim(), username, StringComparison.OrdinalIgnoreCase)))
            errors.Add("Platform mail accounts cannot be used for outreach.");

        if (_platformMail.IsPlatformHost(host))
        {
            var grant = await _grantRepository.GetAsync(businessId, PortalModules.ColdOutreach);
            if (grant is not { IsPlatformSmtpAllowed: true })
                errors.Add("The platform SMTP host is not permitted for this business.");
        }

        return errors;
    }

    private static string? ValidateReason(string? reason, string action)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxReasonLength)
            return $"A {action} reason of 1 to {MaxReasonLength} characters is required.";
        return null;
    }

    private static SenderAccount ToEntity(int businessId, SenderAccountInput input) => new()
    {
        BusinessId = businessId,
        Host = input.Host!.Trim(),
        Port = input.Port,
        SecurityMode = input.SecurityMode,
        Username = input.Username!.Trim(),
        FromAddress = EmailAddressHelper.Normalize(input.FromAddress)!,
        DisplayName = input.DisplayName!.Trim(),
        ReplyToAddress = EmailAddressHelper.Normalize(input.ReplyToAddress),
        DailyCap = input.DailyCap,
        SendDaysMask = input.SendDaysMask,
        SendWindowStartLocal = input.SendWindowStartLocal,
        SendWindowEndLocal = input.SendWindowEndLocal,
        TimeZoneId = input.TimeZoneId!.Trim(),
        Signature = string.IsNullOrWhiteSpace(input.Signature) ? null : input.Signature.Trim()
    };

    private static bool IsMailAuthenticationAffected(SenderAccount before, SenderAccount after) =>
        !string.Equals(before.Host, after.Host, StringComparison.OrdinalIgnoreCase)
        || before.Port != after.Port
        || before.SecurityMode != after.SecurityMode
        || !string.Equals(EmailAddressHelper.GetDomain(before.FromAddress), EmailAddressHelper.GetDomain(after.FromAddress), StringComparison.OrdinalIgnoreCase)
        || !string.Equals(before.FromAddress, after.FromAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary>Old and new values of the fields R2.17 requires to be recorded. Never includes the password.</summary>
    private static List<string> DescribeAuditedChanges(SenderAccount before, SenderAccount after)
    {
        var changes = new List<string>();
        if (before.DailyCap != after.DailyCap)
            changes.Add($"DailyCap {before.DailyCap} -> {after.DailyCap}");
        if (before.SendDaysMask != after.SendDaysMask)
            changes.Add($"SendDaysMask {before.SendDaysMask} -> {after.SendDaysMask}");
        if (before.SendWindowStartLocal != after.SendWindowStartLocal || before.SendWindowEndLocal != after.SendWindowEndLocal)
            changes.Add($"SendWindow {before.SendWindowStartLocal:HH\\:mm}-{before.SendWindowEndLocal:HH\\:mm} -> {after.SendWindowStartLocal:HH\\:mm}-{after.SendWindowEndLocal:HH\\:mm}");
        if (!string.Equals(before.TimeZoneId, after.TimeZoneId, StringComparison.Ordinal))
            changes.Add($"TimeZone {before.TimeZoneId} -> {after.TimeZoneId}");
        if (!string.Equals(before.Host, after.Host, StringComparison.OrdinalIgnoreCase) || before.Port != after.Port || before.SecurityMode != after.SecurityMode)
            changes.Add($"Connection {before.Host}:{before.Port}/{before.SecurityMode} -> {after.Host}:{after.Port}/{after.SecurityMode}");
        if (!string.Equals(before.FromAddress, after.FromAddress, StringComparison.OrdinalIgnoreCase))
            changes.Add($"FromAddress {before.FromAddress} -> {after.FromAddress}");
        return changes;
    }

    private Task<int> AuditAsync(int businessId, int senderAccountId, string action, string actorUserId, string detail) =>
        _auditRepository.InsertAsync(new AuditEntry
        {
            BusinessId = businessId,
            EntityType = AuditEntity,
            EntityId = senderAccountId,
            ActionType = action,
            ActedByUserId = actorUserId,
            Detail = detail
        });
}

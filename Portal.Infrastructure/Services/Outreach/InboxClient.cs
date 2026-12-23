using Portal.Infrastructure.Entities.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>One read of one mailbox folder (R34.8, R34.9).</summary>
/// <param name="ExpectedUidValidity">The UID validity stored by the last read; null on the first read.</param>
/// <param name="AfterUid">Only messages with a higher UID are returned; null on the first read.</param>
public record InboxReadRequest(
    string Host,
    int Port,
    SmtpSecurityMode SecurityMode,
    string Username,
    string Password,
    string FolderName,
    long? ExpectedUidValidity,
    long? AfterUid,
    int MaxMessages);

/// <summary>One message of the folder, reduced to the facts the reader uses.</summary>
public record InboxFetchedMessage(long Uid, InboundMessageFacts Facts);

/// <summary>
/// The result of one read. <paramref name="IsBaseline"/> is true on the first read and after the folder's UID
/// validity changed: nothing is returned and <paramref name="HighestUid"/> is the position to continue from, so
/// old mail is never processed in bulk.
/// </summary>
public record InboxReadResult(
    bool IsSuccess,
    SmtpTestFailureKind FailureKind,
    string? FailureMessage,
    long UidValidity,
    long HighestUid,
    bool IsBaseline,
    IReadOnlyList<InboxFetchedMessage> Messages)
{
    public static InboxReadResult Failed(SmtpTestFailureKind kind, string message) =>
        new(false, kind, message, 0, 0, false, Array.Empty<InboxFetchedMessage>());
}

/// <summary>
/// Reads new messages of a mailbox folder over IMAP without changing anything: the folder is opened
/// read-only, headers and delivery status fields are fetched with PEEK, nothing is flagged, moved or deleted
/// (R34.9). Implemented in Portal.Web with MailKit; tests use a fake.
/// </summary>
public interface IInboxClient
{
    Task<InboxReadResult> ReadAsync(InboxReadRequest request, CancellationToken cancellationToken);
}

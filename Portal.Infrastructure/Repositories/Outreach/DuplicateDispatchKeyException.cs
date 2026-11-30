namespace Portal.Infrastructure.Repositories.Outreach;

/// <summary>
/// Raised when an insert would create a second real message for the same Dispatch_Key
/// (BusinessId, ProspectCampaignId, ProspectId, MessageSequence), R13.6. Maps SQL errors 2601/2627
/// on UX_OutreachMessage_DispatchKey.
/// </summary>
public class DuplicateDispatchKeyException : Exception
{
    public DuplicateDispatchKeyException(int businessId, int campaignId, int prospectId, byte sequence, Exception inner)
        : base($"An outreach message already exists for business {businessId}, campaign {campaignId}, prospect {prospectId}, sequence {sequence}.", inner)
    {
        BusinessId = businessId;
        ProspectCampaignId = campaignId;
        ProspectId = prospectId;
        MessageSequence = sequence;
    }

    public int BusinessId { get; }

    public int ProspectCampaignId { get; }

    public int ProspectId { get; }

    public byte MessageSequence { get; }
}

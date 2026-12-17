using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>What applying a rule did.</summary>
public record DeliveryFailureActionResult(bool IsAddressSuppressed, int CancelledMessages, bool IsSenderPaused, bool IsCampaignPaused);

/// <summary>
/// Applies a matched Delivery_Failure_Rule (R33.7, R33.8) and evaluates the "2 hard bounces in the
/// first 20 sends" stop trigger (R25.11). The one place used by the dispatcher, manual hard bounce
/// outcomes and the phase D inbox reader, so the effect is identical whatever detected the failure.
/// </summary>
public class DeliveryFailureActionService
{
    public const int StopTriggerFirstSends = 20;
    public const int StopTriggerHardBounces = 2;
    public const string StopTriggerReason = "2 hard bounces in first 20 sends";

    private readonly SuppressionService _suppressionService;
    private readonly SenderAccountService _senderAccountService;
    private readonly CampaignOutreachService _campaignService;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly IOutreachAdminAlert _adminAlert;

    public DeliveryFailureActionService(
        SuppressionService suppressionService,
        SenderAccountService senderAccountService,
        CampaignOutreachService campaignService,
        OutreachMessageRepository messageRepository,
        IOutreachAdminAlert adminAlert)
    {
        _suppressionService = suppressionService;
        _senderAccountService = senderAccountService;
        _campaignService = campaignService;
        _messageRepository = messageRepository;
        _adminAlert = adminAlert;
    }

    /// <summary>
    /// Applies <paramref name="rule"/> to a failed or bounced message. <paramref name="outcomeRecordId"/>
    /// links a suppression to the outcome that created it, so rejecting an automatic outcome can
    /// remove exactly that entry (R34). Dry-run messages never create a real suppression (R23.7).
    /// </summary>
    public async Task<DeliveryFailureActionResult> ApplyAsync(int businessId, OutreachMessage message, DeliveryFailureRule rule,
        int? outcomeRecordId = null)
    {
        try
        {
            var isSuppressed = false;
            var cancelled = 0;
            var isSenderPaused = false;
            var isCampaignPaused = false;

            if (rule.Action == DeliveryFailureAction.SuppressAddress && !message.IsDryRun)
            {
                var suppression = await _suppressionService.SuppressAddressAsync(businessId, message.RecipientAddress,
                    SuppressionSource.HardBounce, rule.ReasonName, null, outcomeRecordId);
                isSuppressed = suppression.IsCreated;
                cancelled = suppression.CancelledMessages;
            }

            // R17.1, R33.18: an address the recipient's server refuses is not the sender's fault, so a
            // Permanent recipient rule never pauses a sender, whatever action it was given.
            if (rule.Action == DeliveryFailureAction.PauseSender && message.SenderAccountId.HasValue
                && rule.FailureClass != DeliveryFailureClass.PermanentRecipient)
            {
                var pause = await _senderAccountService.PauseAsync(businessId, message.SenderAccountId.Value, rule.ReasonName, null);
                isSenderPaused = pause.Success;
                if (isSenderPaused)
                    await _adminAlert.RaiseAsync($"sender-paused:{message.SenderAccountId}",
                        $"Sender account {message.SenderAccountId} was paused by the delivery rule \"{rule.ReasonName}\". Its unsent messages were cancelled.",
                        businessId);
            }

            if (rule.IsHardBounce && !message.IsDryRun)
                isCampaignPaused = await EvaluateStopTriggerAsync(businessId, message.ProspectCampaignId);

            return new DeliveryFailureActionResult(isSuppressed, cancelled, isSenderPaused, isCampaignPaused);
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>
    /// Pauses the campaign, cancels its unsent messages and alerts when the hard bounces among its
    /// first 20 sends reach 2 (R25.11). Returns true when the campaign was paused now.
    /// </summary>
    public async Task<bool> EvaluateStopTriggerAsync(int businessId, int campaignId)
    {
        try
        {
            var hardBounces = await _messageRepository.CountHardBouncesInFirstSendsAsync(businessId, campaignId, StopTriggerFirstSends);
            if (hardBounces < StopTriggerHardBounces)
                return false;

            var campaign = await _campaignService.GetCampaignAsync(businessId, campaignId);
            if (campaign == null || campaign.IsOutreachPaused)
                return false;

            var pause = await _campaignService.PauseCampaignAsync(businessId, campaignId, StopTriggerReason, null);
            if (!pause.Success)
                return false;

            await _adminAlert.RaiseAsync($"campaign-stop-trigger:{campaignId}",
                $"Campaign \"{campaign.Name}\" (id {campaignId}) was paused: {StopTriggerReason}. {pause.Data} unsent message(s) cancelled.",
                businessId);
            return true;
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}

using Portal.Infrastructure.Entities.Outreach;
using Portal.Infrastructure.Repositories.Outreach;

namespace Portal.Infrastructure.Services.Outreach;

/// <summary>How an anonymisation ended.</summary>
public enum AnonymisationOutcome
{
    Done,
    NotFound,
    AlreadyAnonymised,

    /// <summary>An email of the prospect is being handed to the mail server right now; nothing was changed.</summary>
    MessageInFlight
}

/// <summary>
/// The one place that removes a person from the outreach data (R26.3, R26.8, R26.15). Removal means
/// anonymising in place: what identifies the person and the content of the emails are wiped, and the
/// prospect, message, outcome and attribution rows stay as anonymous facts so every report figure
/// (R27) is unchanged. The suppression entry always stays. Everything happens in one transaction: a
/// failure part-way rolls all of it back (R26.9). Used by the retention job and the subject access tool.
/// </summary>
public class OutreachAnonymiser
{
    private const string CancelReason = "Prospect anonymised.";

    private readonly ProspectAnonymisationRepository _anonymisationRepository;
    private readonly OutreachMessageRepository _messageRepository;
    private readonly OutreachTransaction _transaction;

    public OutreachAnonymiser(ProspectAnonymisationRepository anonymisationRepository, OutreachMessageRepository messageRepository,
        OutreachTransaction transaction)
    {
        _anonymisationRepository = anonymisationRepository;
        _messageRepository = messageRepository;
        _transaction = transaction;
    }

    /// <summary>
    /// Anonymises one prospect: cancels its unsent emails, wipes the identifying data and the email
    /// content, and records why and by whom. <paramref name="actedByUserId"/> is null for the retention job.
    /// </summary>
    public async Task<AnonymisationOutcome> AnonymiseAsync(int businessId, int prospectId, AnonymisationReason reason, string? actedByUserId)
    {
        try
        {
            return await _transaction.RunAsync(async () =>
            {
                if (!await _anonymisationRepository.ProspectExistsAsync(businessId, prospectId))
                    return AnonymisationOutcome.NotFound;

                var existing = await _anonymisationRepository.GetAsync(businessId, prospectId);
                if (existing is { IsIdentityRemoved: true })
                    return AnonymisationOutcome.AlreadyAnonymised;

                // An email being handed to the mail server cannot be recalled or blanked mid-send.
                if (await _anonymisationRepository.CountSendingAsync(businessId, prospectId) > 0)
                    return AnonymisationOutcome.MessageInFlight;

                await _messageRepository.CancelUnsentForProspectAsync(businessId, prospectId, CancelReason);
                await _anonymisationRepository.WipeIdentityAsync(businessId, prospectId);
                await _anonymisationRepository.UpsertAsync(businessId, prospectId, reason, true, actedByUserId);
                return AnonymisationOutcome.Done;
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }

    /// <summary>Clears only the research data of a disqualified prospect (R26.15); the address stays recognised.</summary>
    public async Task<AnonymisationOutcome> ClearResearchAsync(int businessId, int prospectId)
    {
        try
        {
            return await _transaction.RunAsync(async () =>
            {
                if (!await _anonymisationRepository.ProspectExistsAsync(businessId, prospectId))
                    return AnonymisationOutcome.NotFound;

                if (await _anonymisationRepository.GetAsync(businessId, prospectId) != null)
                    return AnonymisationOutcome.AlreadyAnonymised;

                await _anonymisationRepository.ClearResearchDataAsync(businessId, prospectId);
                await _anonymisationRepository.UpsertAsync(businessId, prospectId, AnonymisationReason.DisqualifiedResearchCleared, false, null);
                return AnonymisationOutcome.Done;
            });
        }
        catch (Exception ex)
        {
            throw;
        }
    }
}

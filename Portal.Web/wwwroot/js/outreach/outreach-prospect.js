/**
 * Cold email outreach: the Email outreach section of the prospect page.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2.
 */
(function () {
    'use strict';

    function root() { return document.getElementById('emailOutreach'); }
    function prospectId() { return parseInt(root().dataset.prospectId, 10); }
    function messageId() { return parseInt(root().dataset.messageId, 10); }
    function rowVersion() { return root().dataset.rowVersion; }

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    async function postJson(url, payload) {
        var response = await fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
            body: JSON.stringify(payload)
        });
        return await response.json();
    }

    function val(id) { var el = document.getElementById(id); return el ? el.value : ''; }
    function trimOrNull(id) { var v = val(id).trim(); return v === '' ? null : v; }

    /** Escaped text with each sentence on its own line, for every outreach dialog. */
    function asLines(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML.replace(/([.?!])\s+(?=[A-Z0-9"(])/g, '$1<br>');
    }

    /** Swal.fire with each sentence of the plain text on a new line; html dialogs are left as they are. */
    function fire(options) {
        if (options && typeof options.text === 'string' && !options.html) {
            options.html = asLines(options.text);
            delete options.text;
        }
        return Swal['fire'](options);
    }

    function err(text) { return fire({ icon: 'error', title: 'Error', text: text || 'Something went wrong. Please try again.', confirmButtonColor: '#0D5EA6' }); }

    async function run(message, url, payload) {
        BlockUI.show(message);
        try {
            var result = await postJson(url, payload);
            BlockUI.hide();
            if (result.success) {
                fire({ icon: 'success', title: 'Done', text: result.message, confirmButtonColor: '#0D5EA6' })
                    .then(function () { window.location.reload(); });
            } else {
                err(result.message);
            }
        } catch (e) {
            BlockUI.hide();
            err('An unexpected error occurred.');
        }
    }

    async function confirm(title, text, confirmText, color) {
        var answer = await fire({
            title: title, text: text, icon: 'question', showCancelButton: true,
            confirmButtonText: confirmText, cancelButtonText: 'Cancel', confirmButtonColor: color || '#0D5EA6'
        });
        return answer.isConfirmed;
    }

    window.oxSaveEligibility = function () {
        run('Saving...', '/Outreach/AxPostSaveProspectEligibility', {
            prospectId: prospectId(),
            corporateLegalStatus: trimOrNull('oxLegalStatus'),
            evidenceUrl: trimOrNull('oxEvidenceUrl')
        });
    };

    // ---- outcomes (task 16): the server checks every rule again and runs the cascades in one transaction
    var OUTCOME = { positive: 1, question: 2, neutral: 3, negative: 4, optOut: 5, hardBounce: 6, temporary: 7, outOfOffice: 8, noResponse: 9 };
    var OUTCOME_EFFECTS = {
        1: 'Cancels the unsent follow-up of this prospect.',
        2: 'Cancels the unsent follow-up of this prospect.',
        3: 'Cancels the unsent follow-up of this prospect.',
        4: 'Cancels every unsent email of this prospect and puts the address on the suppression list, so no campaign emails it again.',
        5: 'Puts the address on the suppression list and cancels every unsent email to it. Write what the reply said in the note (required).',
        6: 'Puts the address on the suppression list and cancels every unsent email to it. Two hard bounces in the first 20 sends pause the campaign.',
        7: 'Recorded only. Retrying a failed email is done from its delivery status.',
        8: 'Recorded only. The follow-up keeps its schedule.',
        9: 'Recorded only.'
    };

    function selectedOutcome() { return parseInt(val('oxOutcomeType'), 10); }

    window.oxOutcomeTypeChanged = function () {
        var type = selectedOutcome();
        var reasonField = document.getElementById('oxBounceReasonField');
        if (reasonField) reasonField.style.display = type === OUTCOME.hardBounce ? '' : 'none';
        var label = document.getElementById('oxOutcomeNoteLabel');
        if (label) label.textContent = type === OUTCOME.optOut ? 'Reason (required, up to 500 characters)' : 'Note (optional, up to 1000 characters)';
        var effect = document.getElementById('oxOutcomeEffect');
        if (effect) effect.textContent = OUTCOME_EFFECTS[type] || '';
    };

    window.oxRecordOutcome = async function () {
        var type = selectedOutcome();
        var note = val('oxOutcomeNote').trim();
        var reasonId = type === OUTCOME.hardBounce ? parseInt(val('oxBounceReason'), 10) : null;

        if (type === OUTCOME.optOut && (note === '' || note.length > 500)) {
            fire({ icon: 'warning', title: 'Reason needed', text: 'Write what the reply said, up to 500 characters. It is stored with the suppression entry.', confirmButtonColor: '#0D5EA6' });
            return;
        }
        if (type === OUTCOME.hardBounce && !reasonId) {
            fire({ icon: 'warning', title: 'Reason needed', text: 'Choose the hard bounce reason from the list.', confirmButtonColor: '#0D5EA6' });
            return;
        }

        var select = document.getElementById('oxOutcomeType');
        var label = select.options[select.selectedIndex].text;
        var isStrong = type === OUTCOME.negative || type === OUTCOME.optOut || type === OUTCOME.hardBounce;
        var answer = await fire({
            title: 'Record "' + label + '"?',
            text: (OUTCOME_EFFECTS[type] || '') + ' This cannot be undone here.',
            icon: isStrong ? 'warning' : 'question', showCancelButton: true,
            confirmButtonText: 'Record', cancelButtonText: 'Cancel', confirmButtonColor: isStrong ? '#C24A4A' : '#0D5EA6'
        });
        if (!answer.isConfirmed) return;

        var section = document.getElementById('oxOutcomes');
        run('Recording...', '/Outreach/AxPostRecordOutcome', {
            prospectId: prospectId(),
            campaignId: parseInt(section.dataset.campaignId, 10),
            outcomeType: type,
            note: note === '' ? null : note,
            deliveryFailureRuleId: reasonId
        });
    };

    function initOutcomeForm() {
        if (document.getElementById('oxOutcomeType')) window.oxOutcomeTypeChanged();
    }
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', initOutcomeForm);
    else initOutcomeForm();

    window.oxVerifyAddress = async function () {
        if (!await confirm('Mark the address as verified?',
            'Confirm that you found this exact address on the page entered, published by the company itself.', 'Mark verified')) return;
        run('Saving...', '/Outreach/AxPostVerifyProspectEmail', { prospectId: prospectId(), verifiedPageUrl: trimOrNull('oxVerifiedPage') });
    };

    window.oxSaveDraft = function () {
        run('Saving...', '/Outreach/AxPostSaveOutreachDraft', {
            messageId: messageId(), rowVersion: rowVersion(), subject: val('oxSubject'), body: val('oxBody')
        });
    };

    window.oxApprove = async function () {
        if (!await confirm('Approve this email?', 'The exact text and footer shown in the preview are approved. Any later edit clears the approval.', 'Approve')) return;
        run('Approving...', '/Outreach/AxPostApproveOutreachMessage', { messageId: messageId(), rowVersion: rowVersion() });
    };

    window.oxRevoke = async function () {
        var answer = await fire({
            title: 'Revoke the approval?',
            text: 'The email goes back to Draft and is not sent.',
            input: 'textarea', inputLabel: 'Reason', inputAttributes: { maxlength: 500, 'aria-label': 'Reason' },
            showCancelButton: true, confirmButtonText: 'Revoke', cancelButtonText: 'Cancel', confirmButtonColor: '#C24A4A',
            inputValidator: function (value) { return value && value.trim() ? null : 'A reason is required.'; }
        });
        if (!answer.isConfirmed) return;
        run('Revoking...', '/Outreach/AxPostRevokeOutreachMessage', { messageId: messageId(), reason: answer.value.trim() });
    };

    window.oxResolveUnknown = async function (resolution) {
        var sent = resolution === 1;
        if (!await confirm(sent ? 'Record as sent?' : 'Record as not sent?',
            sent ? 'Use this only when you saw the email in the sent folder or the recipient replied. The activity is then added.'
                 : 'The email becomes Failed. It is sent again only if you choose Retry.',
            sent ? 'Confirmed sent' : 'Confirmed not sent')) return;
        run('Saving...', '/Outreach/AxPostResolveUnknownMessage', { messageId: messageId(), resolution: resolution });
    };

    window.oxRetry = async function () {
        if (!await confirm('Retry this email?', 'It goes back to the queue with its approval and is checked again before sending.', 'Retry')) return;
        run('Retrying...', '/Outreach/AxPostRetryOutreachMessage', { messageId: messageId() });
    };

    window.oxCorrectAddress = async function () {
        var answer = await fire({
            title: 'Correct the address',
            text: 'The email goes back to Draft and needs a new approval. Verify the new address first.',
            input: 'email', inputLabel: 'New address', inputAttributes: { maxlength: 254, 'aria-label': 'New address' },
            showCancelButton: true, confirmButtonText: 'Save address', cancelButtonText: 'Cancel', confirmButtonColor: '#0D5EA6'
        });
        if (!answer.isConfirmed) return;
        run('Saving...', '/Outreach/AxPostCorrectOutreachAddress', { messageId: messageId(), address: answer.value.trim() });
    };

    window.oxResend = async function () {
        if (!await confirm('Move the email back to Draft?', 'It keeps the same send slot and needs a new approval before it is sent again.', 'Back to Draft')) return;
        run('Saving...', '/Outreach/AxPostResendOutreachMessage', { messageId: messageId() });
    };
})();

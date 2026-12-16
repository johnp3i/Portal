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

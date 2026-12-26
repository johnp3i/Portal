/**
 * Cold email outreach: Delivery problems (task 18.1). The list is server-rendered from the query
 * string; the row actions call the same endpoints as the prospect page, which re-check every
 * condition (eligibility, suppression, approval, market policy).
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2, then reload.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    function rowOf(button) {
        var row = button.closest('tr');
        return { id: Number(row.getAttribute('data-message-id')), recipient: row.getAttribute('data-recipient') || '' };
    }

    async function post(blockMessage, url, payload) {
        BlockUI.show(blockMessage);
        try {
            var response = await fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
                body: JSON.stringify(payload)
            });
            var result = await response.json();
            BlockUI.hide();
            if (result.success) {
                Swal.fire({ icon: 'success', title: 'Done', text: result.message, confirmButtonColor: BLUE })
                    .then(function () { window.location.reload(); });
            } else {
                Swal.fire({ icon: 'warning', title: 'Not possible', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: BLUE });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    }

    window.oxDpRetry = async function (button) {
        var row = rowOf(button);
        var answer = await Swal.fire({
            title: 'Retry this email?',
            html: 'The email to <b>' + escapeHtml(row.recipient) + '</b> goes back to the queue with its approval and the same daily cap.<br>' +
                'It is checked again before sending.',
            icon: 'question', showCancelButton: true, confirmButtonText: 'Retry', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (!answer.isConfirmed) return;
        post('Retrying...', '/Outreach/AxPostRetryOutreachMessage', { messageId: row.id });
    };

    window.oxDpRetryAll = async function (button) {
        var campaignId = Number(button.getAttribute('data-campaign-id'));
        var campaignName = button.getAttribute('data-campaign-name') || '';
        var answer = await Swal.fire({
            title: 'Retry all eligible emails?',
            html: 'Every failed email of <b>' + escapeHtml(campaignName) + '</b> that may be retried goes back to the queue with its approval. ' +
                'Emails in Unknown status are never touched, and each email is checked again before sending.',
            icon: 'question', showCancelButton: true, confirmButtonText: 'Retry all eligible', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (!answer.isConfirmed) return;
        post('Retrying...', '/Outreach/AxPostRetryAllEligible', { campaignId: campaignId });
    };

    window.oxDpCorrectAddress = async function (button) {
        var row = rowOf(button);
        var answer = await Swal.fire({
            title: 'Correct the address',
            html: 'The server said <b>' + escapeHtml(row.recipient) + '</b> does not work.<br>' +
                'The email goes back to Draft and needs a new approval. Verify the new address first.',
            input: 'email', inputLabel: 'New address', inputAttributes: { maxlength: '254', 'aria-label': 'New address' },
            showCancelButton: true, confirmButtonText: 'Save address', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (!answer.isConfirmed) return;
        post('Saving...', '/Outreach/AxPostCorrectOutreachAddress', { messageId: row.id, address: answer.value.trim() });
    };

    window.oxDpReconcile = async function (button) {
        var row = rowOf(button);
        var answer = await Swal.fire({
            title: 'Reconcile this email',
            html: 'Check the sent items of the sender mailbox for the email to <b>' + escapeHtml(row.recipient) + '</b>.<br>' +
                '<b>Confirmed sent</b>: you saw it in the sent folder or the recipient replied. The activity is then added.<br>' +
                '<b>Confirmed not sent</b>: the email becomes Failed and is sent again only if you choose Retry.',
            icon: 'question', showCancelButton: true, showDenyButton: true,
            confirmButtonText: 'Confirmed sent', denyButtonText: 'Confirmed not sent', cancelButtonText: 'Cancel',
            confirmButtonColor: BLUE, denyButtonColor: '#5A6A7A'
        });
        if (answer.isConfirmed) post('Saving...', '/Outreach/AxPostResolveUnknownMessage', { messageId: row.id, resolution: 1 });
        else if (answer.isDenied) post('Saving...', '/Outreach/AxPostResolveUnknownMessage', { messageId: row.id, resolution: 2 });
    };
})();

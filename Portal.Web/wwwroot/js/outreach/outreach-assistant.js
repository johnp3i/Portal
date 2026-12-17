/**
 * Cold email outreach: the Cold Outreach assistant page (task 17.1). Enable, disable with a
 * reason (kill switch, R25.2) and one all-or-nothing save of every limit (R28.15, R28.16).
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2, then reload.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';
    var RED = '#C24A4A';
    var NOT_RECALLED = 'Mail already submitted to the mail server is not recalled.';

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    /** Each line of a server message on its own line, escaped. */
    function lines(text) {
        return escapeHtml(text).split('\n').join('<br>');
    }

    async function post(blockMessage, url, payload, successTitle) {
        BlockUI.show(blockMessage);
        try {
            var response = await fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
                body: JSON.stringify(payload || {})
            });
            var result = await response.json();
            BlockUI.hide();
            if (result.success) {
                Swal.fire({ icon: 'success', title: successTitle, html: lines(result.message), confirmButtonColor: BLUE })
                    .then(function () { window.location.reload(); });
            } else {
                Swal.fire({ icon: 'warning', title: 'Not saved', html: lines(result.message || 'Something went wrong. Please try again.'), confirmButtonColor: BLUE });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    }

    window.oxAssistantEnable = async function () {
        var answer = await Swal.fire({
            title: 'Enable the Cold Outreach assistant?',
            html: 'Approved emails are then sent within the send window and the daily limits.<br>Each email is checked again just before sending.',
            icon: 'question', showCancelButton: true, confirmButtonText: 'Enable', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (answer.isConfirmed) post('Enabling...', '/Outreach/AxPostEnableColdOutreachAssistant', {}, 'Enabled');
    };

    window.oxAssistantDisable = async function () {
        var answer = await Swal.fire({
            title: 'Disable the Cold Outreach assistant?',
            html: 'Every Draft, Approved and Queued email of the business is cancelled.<br>' + NOT_RECALLED,
            icon: 'warning', input: 'textarea', inputLabel: 'Reason (required, up to 500 characters)',
            inputAttributes: { maxlength: '500', 'aria-label': 'Reason for disabling' },
            showCancelButton: true, confirmButtonText: 'Disable and cancel unsent', cancelButtonText: 'Cancel', confirmButtonColor: RED,
            inputValidator: function (value) {
                var text = (value || '').trim();
                if (!text) return 'Enter a reason.';
                if (text.length > 500) return 'At most 500 characters.';
                return null;
            }
        });
        if (answer.isConfirmed) post('Disabling...', '/Outreach/AxPostDisableColdOutreachAssistant', { reason: answer.value.trim() }, 'Disabled');
    };

    /** A whole number, or null so the server names the field and its range. */
    function wholeNumber(input) {
        var text = (input.value || '').trim();
        return /^\d{1,4}$/.test(text) ? parseInt(text, 10) : null;
    }

    window.oxSaveLimits = async function () {
        var campaigns = [];
        var senders = [];
        var problems = [];
        var ceiling = null;

        document.querySelectorAll('#oxLimits tr[data-campaign-id]').forEach(function (row) {
            var name = row.getAttribute('data-campaign-name');
            var limitInput = row.querySelector('[data-field="limit"]');
            var delayInput = row.querySelector('[data-field="delay"]');
            var limit = wholeNumber(limitInput);
            var delay = wholeNumber(delayInput);
            ceiling = Number(limitInput.getAttribute('max'));
            var maxDelay = Number(delayInput.getAttribute('max'));

            limitInput.classList.toggle('bad', limit === null || limit < 1 || limit > ceiling);
            delayInput.classList.toggle('bad', delay === null || delay < 1 || delay > maxDelay);
            if (limitInput.classList.contains('bad')) problems.push(name + ': campaign daily limit must be a whole number from 1 to ' + ceiling + '.');
            if (delayInput.classList.contains('bad')) problems.push(name + ': follow-up delay must be a whole number of business days from 1 to ' + maxDelay + '.');

            campaigns.push({ campaignId: Number(row.getAttribute('data-campaign-id')), emailDailyLimit: limit, followUpDelayBusinessDays: delay });

            var capInput = row.querySelector('[data-sender-id]');
            if (capInput) {
                var cap = wholeNumber(capInput);
                var max = Number(capInput.getAttribute('max'));
                capInput.classList.toggle('bad', cap === null || cap < 1 || cap > max);
                if (capInput.classList.contains('bad')) problems.push(capInput.getAttribute('data-sender-name') + ': account daily cap must be a whole number from 1 to ' + max + '.');
                senders.push({ senderId: Number(capInput.getAttribute('data-sender-id')), dailyCap: cap });
            }
        });

        if (problems.length > 0) {
            Swal.fire({ icon: 'error', title: 'Nothing was saved', html: 'Fix these values first:<br>' + problems.map(escapeHtml).join('<br>'), confirmButtonColor: BLUE });
            return;
        }

        var answer = await Swal.fire({
            title: 'Save the limits?',
            html: 'Changed values apply from the next dispatcher cycle and each one is logged.<br>Emails already being sent are not affected.',
            icon: 'question', showCancelButton: true, confirmButtonText: 'Save limits', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (answer.isConfirmed) post('Saving...', '/Outreach/AxPostSaveAssistantLimits', { campaigns: campaigns, senders: senders }, 'Saved');
    };
})();

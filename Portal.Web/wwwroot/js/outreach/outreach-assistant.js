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

    /**
     * Checks one field and shows the reason right under it. Returns null when valid, otherwise a
     * sentence naming whose value it is, what was entered and the allowed range.
     */
    function checkField(input, owner) {
        var value = wholeNumber(input);
        var max = Number(input.getAttribute('max'));
        var label = input.getAttribute('data-label');
        var unit = input.getAttribute('data-field') === 'delay' ? ' business days' : '';
        var entered = (input.value || '').trim();
        var message = null;

        if (entered === '') message = 'Enter a value from 1 to ' + max + unit + '.';
        else if (value === null) message = '"' + entered + '" is not a whole number. Use 1 to ' + max + unit + '.';
        else if (value < 1) message = entered + ' is too low. The lowest is 1.';
        else if (value > max) message = entered + ' is too high. The highest is ' + max + unit + '.';

        input.classList.toggle('bad', message !== null);
        var slot = input.parentElement.querySelector('.ox-field-error');
        if (!slot) {
            slot = document.createElement('div');
            slot.className = 'ox-field-error';
            input.insertAdjacentElement('afterend', slot);
        }
        slot.textContent = message || '';
        slot.style.display = message ? '' : 'none';

        return message ? { text: owner + ' · ' + label + ': ' + message, value: value } : { text: null, value: value };
    }

    function showProblems(problems) {
        var box = document.getElementById('oxLimitsErrors');
        if (!box) return;
        if (problems.length === 0) {
            box.style.display = 'none';
            box.innerHTML = '';
            return;
        }
        box.innerHTML = '<b>Nothing is saved until these are fixed.</b> Your saved limits stay as they are; the dispatcher keeps using them.' +
            '<ul style="margin:6px 0 0 18px;">' + problems.map(function (p) { return '<li>' + escapeHtml(p) + '</li>'; }).join('') + '</ul>';
        box.style.display = '';
    }

    /** Reads and checks every field; also used live as the operator types. */
    function collect() {
        var campaigns = [];
        var senders = [];
        var problems = [];

        document.querySelectorAll('#oxLimits tr[data-campaign-id]').forEach(function (row) {
            var name = row.getAttribute('data-campaign-name');
            var limit = checkField(row.querySelector('[data-field="limit"]'), name);
            var delay = checkField(row.querySelector('[data-field="delay"]'), name);
            if (limit.text) problems.push(limit.text);
            if (delay.text) problems.push(delay.text);
            campaigns.push({ campaignId: Number(row.getAttribute('data-campaign-id')), emailDailyLimit: limit.value, followUpDelayBusinessDays: delay.value });

            var capInput = row.querySelector('[data-sender-id]');
            if (capInput) {
                var cap = checkField(capInput, capInput.getAttribute('data-sender-name'));
                if (cap.text) problems.push(cap.text);
                senders.push({ senderId: Number(capInput.getAttribute('data-sender-id')), dailyCap: cap.value });
            }
        });

        showProblems(problems);
        return { campaigns: campaigns, senders: senders, problems: problems };
    }

    document.addEventListener('input', function (event) {
        if (event.target.classList && event.target.classList.contains('ox-limit-input')) collect();
    });

    window.oxSaveLimits = async function () {
        var data = collect();
        var campaigns = data.campaigns;
        var senders = data.senders;
        var problems = data.problems;

        if (problems.length > 0) {
            Swal.fire({
                icon: 'error', title: 'Nothing was saved',
                html: '<div style="text-align:left;">Every value is saved together, so one wrong value stops the whole save. ' +
                    'Your saved limits stay as they are.<ul style="margin:8px 0 0 18px;">' +
                    problems.map(function (p) { return '<li>' + escapeHtml(p) + '</li>'; }).join('') +
                    '</ul><div style="margin-top:8px;">The fields are marked in red on the page.</div></div>',
                confirmButtonColor: BLUE
            });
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

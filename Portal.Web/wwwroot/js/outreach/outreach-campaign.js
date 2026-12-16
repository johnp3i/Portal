/**
 * Cold email outreach: campaign email settings.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2.
 */
(function () {
    'use strict';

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
    function intOrNull(id) { var v = val(id); return v === '' ? null : parseInt(v, 10); }
    function trimOrNull(id) { var v = val(id).trim(); return v === '' ? null : v; }
    function campaignId() { return parseInt(val('campaignId'), 10); }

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

    async function run(message, action) {
        BlockUI.show(message);
        try {
            var result = await action();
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

    var configFields = ['emailChannel', 'emailMarket', 'emailRegion', 'emailSender', 'emailProfile', 'emailWeeklyTarget'];
    var savedConfig = {};
    document.addEventListener('DOMContentLoaded', function () {
        configFields.forEach(function (id) { savedConfig[id] = val(id); });
    });

    function hasUnsavedConfig() {
        return configFields.some(function (id) { return savedConfig[id] !== undefined && savedConfig[id] !== val(id); });
    }

    /** A list as plain, safely escaped HTML lines (the items already carry their own numbers). */
    function lines(items) {
        return items.map(function (item) {
            var span = document.createElement('span');
            span.textContent = item;
            return span.innerHTML;
        }).join('<br>');
    }

    window.saveEmailSettings = function () {
        var weekly = val('emailWeeklyTarget').trim();
        run('Saving...', function () {
            return postJson('/Outreach/AxPostSaveCampaignEmailSettings', {
                campaignId: campaignId(),
                channel: parseInt(val('emailChannel'), 10),
                senderAccountId: intOrNull('emailSender'),
                outreachProfileId: intOrNull('emailProfile'),
                marketCode: trimOrNull('emailMarket'),
                regionLabel: trimOrNull('emailRegion'),
                weeklyTarget: weekly === '' ? null : parseInt(weekly, 10)
            });
        });
    };

    window.activateCampaign = async function (event) {
        // The checks are computed from the saved settings, so unsaved changes come first.
        if (hasUnsavedConfig()) {
            fire({
                icon: 'warning', title: 'Save the configuration first',
                text: 'You changed the configuration above. Save it, then activate; activation checks the saved settings.',
                confirmButtonColor: '#0D5EA6'
            });
            return;
        }

        var button = document.querySelector('[data-problems]');
        var problems = button ? JSON.parse(button.getAttribute('data-problems') || '[]') : [];
        if (problems.length > 0) {
            fire({
                icon: 'warning', title: 'Not ready to activate',
                html: '<div style="text-align:left;">Complete these first:<br><br>' + lines(problems) + '</div>',
                confirmButtonColor: '#0D5EA6'
            });
            return;
        }

        var confirm = await fire({
            title: 'Activate this campaign for email?',
            text: 'Approved emails of this campaign can then be sent within the limits and send window. Nothing is sent right now.',
            icon: 'question',
            showCancelButton: true,
            confirmButtonText: 'Activate',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#0D5EA6'
        });
        if (!confirm.isConfirmed) return;
        run('Activating...', function () { return postJson('/Outreach/AxPostActivateCampaign', { campaignId: campaignId() }); });
    };

    window.saveTestMailboxes = function () {
        var addresses = [];
        document.querySelectorAll('#testMailboxes input').forEach(function (input) {
            if (input.value.trim() !== '') addresses.push(input.value.trim());
        });
        run('Saving...', function () {
            return postJson('/Outreach/AxPostSaveTestMailboxes', { campaignId: campaignId(), addresses: addresses });
        });
    };

    window.switchDryRunOn = async function () {
        var confirm = await fire({
            title: 'Switch dry run on?',
            text: 'Real emails of this campaign stop. New emails go only to the test mailboxes.',
            icon: 'warning',
            showCancelButton: true,
            confirmButtonText: 'Switch on',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#0D5EA6'
        });
        if (!confirm.isConfirmed) return;
        run('Switching...', function () { return postJson('/Outreach/AxPostEnableDryRun', { campaignId: campaignId() }); });
    };

    window.switchDryRunOff = async function () {
        BlockUI.show('Checking...');
        var preview;
        try {
            var response = await fetch('/Outreach/AxGetDryRunOffPreview?campaignId=' + encodeURIComponent(campaignId()));
            preview = await response.json();
            BlockUI.hide();
        } catch (e) {
            BlockUI.hide();
            err('An unexpected error occurred.');
            return;
        }

        if (!preview.success) { err(preview.message); return; }
        var data = preview.data;
        if (!data.canSwitch) {
            fire({
                icon: 'warning',
                title: 'Dry run stays on',
                html: '<div style="text-align:left;">Complete these go-live items first:<br><br>' + lines(data.incompleteItems) +
                    '<br><br>Each item explains how to complete it in the Go-live checklist on this page.</div>',
                confirmButtonColor: '#0D5EA6'
            });
            return;
        }

        var confirm = await fire({
            title: 'Switch dry run off?',
            text: 'Real emails will go to prospects. ' + data.realMessagesToCreate + ' real email(s) will be created and ' +
                data.approvalsToCarryOver + ' approval(s) carried over; the others need a new approval. Unsent dry-run emails are cancelled. Mail already submitted is not recalled.',
            icon: 'warning',
            showCancelButton: true,
            confirmButtonText: 'Switch off and go live',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#C24A4A'
        });
        if (!confirm.isConfirmed) return;
        run('Switching...', function () { return postJson('/Outreach/AxPostDisableDryRun', { campaignId: campaignId() }); });
    };

    // ---- go-live items 2 to 4 and the DKIM note (R24.3 to R24.8): Super Admin or founder only, checked on the server
    var MAX_TEXT = 500;
    var OPT_OUT_TESTED = 2;

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    // ---- campaign kill switch (R25): the server requires the reason again
    function reasonValidator(value) {
        var text = (value || '').trim();
        if (!text) return 'Enter a reason.';
        if (text.length > 500) return 'At most 500 characters.';
        return null;
    }

    /** Pauses this campaign's email. <trigger> (from a stop trigger) pre-fills the reason. */
    window.pauseCampaignEmail = async function (trigger) {
        var answer = await Swal['fire']({
            title: 'Pause this campaign\'s email?',
            html: 'The dispatcher stops sending for this campaign from its next cycle.<br>' +
                '<b>Its unsent emails (Draft, Approved and Queued) are cancelled.</b><br>' +
                'Mail already submitted to the mail server cannot be recalled.',
            icon: 'warning', input: 'textarea', inputLabel: 'Reason (required, up to 500 characters)',
            inputValue: typeof trigger === 'string' ? trigger : '',
            inputAttributes: { maxlength: '500', 'aria-label': 'Reason for pausing' },
            showCancelButton: true, confirmButtonText: 'Pause and cancel unsent', cancelButtonText: 'Cancel', confirmButtonColor: '#C24A4A',
            inputValidator: reasonValidator
        });
        if (!answer.isConfirmed) return;
        run('Pausing...', function () {
            return postJson('/Outreach/AxPostPauseCampaignEmail', { campaignId: campaignId(), reason: answer.value.trim() });
        });
    };

    window.resumeCampaignEmail = async function () {
        var answer = await Swal['fire']({
            title: 'Resume this campaign\'s email?',
            html: 'The dispatcher can send for this campaign again from its next cycle.<br>' +
                'Emails cancelled by the pause stay cancelled; import the workbook again to create new drafts.',
            icon: 'question', input: 'textarea', inputLabel: 'Reason (required, up to 500 characters)',
            inputAttributes: { maxlength: '500', 'aria-label': 'Reason for resuming' },
            showCancelButton: true, confirmButtonText: 'Resume', cancelButtonText: 'Cancel', confirmButtonColor: '#0D5EA6',
            inputValidator: reasonValidator
        });
        if (!answer.isConfirmed) return;
        run('Resuming...', function () {
            return postJson('/Outreach/AxPostResumeCampaignEmail', { campaignId: campaignId(), reason: answer.value.trim() });
        });
    };

    window.recordGoLiveItem = async function (itemKey, button) {
        var name = escapeHtml(button.getAttribute('data-name'));
        var isSender = button.getAttribute('data-scope') === 'Sender';
        var html = 'Confirm that <b>' + name + '</b> is done.<br>' +
            (isSender ? 'It is recorded once for this campaign\'s sender and applies to every campaign that uses it.' : 'It is recorded for this campaign.') +
            '<br>Your name and the time are saved.';
        if (itemKey === OPT_OUT_TESTED)
            html += '<br><br><b>Note:</b> record this only after the opt-out link of a dry-run email opened the opt-out page and a reply "unsubscribe" reached you.';

        var answer = await fire({
            title: 'Record this item?',
            html: html,
            icon: 'question',
            input: 'text',
            inputLabel: 'Note or reference (optional)',
            inputAttributes: { maxlength: MAX_TEXT },
            inputValidator: function (value) {
                return (value || '').trim().length > MAX_TEXT ? 'The note must be at most ' + MAX_TEXT + ' characters.' : null;
            },
            showCancelButton: true,
            confirmButtonText: 'Record',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#0D5EA6'
        });
        if (!answer.isConfirmed) return;

        var note = (answer.value || '').trim();
        run('Recording...', function () {
            return postJson('/Outreach/AxPostRecordGoLiveItem', { campaignId: campaignId(), itemKey: itemKey, note: note === '' ? null : note });
        });
    };

    window.clearGoLiveItem = async function (itemKey, button) {
        var answer = await fire({
            title: 'Clear this item?',
            html: '<b>' + escapeHtml(button.getAttribute('data-name')) + '</b> becomes not completed.<br>' +
                'Real emails that depend on it stop before their next send attempt.<br>Mail already submitted is not recalled.',
            icon: 'warning',
            input: 'text',
            inputLabel: 'Reason (required)',
            inputAttributes: { maxlength: MAX_TEXT },
            inputValidator: function (value) {
                var trimmed = (value || '').trim();
                if (!trimmed) return 'A reason is required.';
                if (trimmed.length > MAX_TEXT) return 'The reason must be at most ' + MAX_TEXT + ' characters.';
                return null;
            },
            showCancelButton: true,
            confirmButtonText: 'Yes, clear',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#C24A4A'
        });
        if (!answer.isConfirmed) return;

        run('Clearing...', function () {
            return postJson('/Outreach/AxPostClearGoLiveItem', { campaignId: campaignId(), itemKey: itemKey, reason: answer.value.trim() });
        });
    };
})();

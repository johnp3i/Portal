/**
 * Cold email outreach: reviewing automatic outcomes and designating reviewers.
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

    /** Escaped text with each sentence on its own line. */
    function asLines(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML.replace(/([.?!])\s+(?=[A-Z0-9"(])/g, '$1<br>');
    }

    function fire(options) {
        if (options && typeof options.text === 'string' && !options.html) {
            options.html = asLines(options.text);
            delete options.text;
        }
        return Swal['fire'](options);
    }

    async function run(message, action) {
        BlockUI.show(message);
        try {
            var result = await action();
            BlockUI.hide();
            if (result.success) {
                await fire({ icon: 'success', title: 'Done', text: result.message, confirmButtonColor: '#0D5EA6' });
                window.location.reload();
            } else {
                fire({ icon: 'error', title: 'Error', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: '#0D5EA6' });
            }
        } catch (e) {
            BlockUI.hide();
            fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: '#0D5EA6' });
        }
    }

    window.confirmOutcome = async function (id) {
        var answer = await fire({
            title: 'Confirm this outcome?',
            text: 'The outcome stays as recorded and leaves the review list.',
            icon: 'question',
            showCancelButton: true,
            confirmButtonText: 'Confirm',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#0D5EA6'
        });
        if (!answer.isConfirmed) return;
        run('Confirming...', function () { return postJson('/Outreach/AxPostConfirmOutcome', { id: id }); });
    };

    window.rejectOutcome = async function (id, isSuppressed) {
        var answer = await fire({
            title: 'Reject this outcome?',
            text: (isSuppressed ? 'The address is removed from the suppression list again. ' : '')
                + 'Emails the outcome cancelled stay cancelled; create and approve them again if you want them sent.',
            icon: 'warning',
            input: 'textarea',
            inputLabel: 'Reason',
            inputAttributes: { maxlength: 500, 'aria-label': 'Reason' },
            showCancelButton: true,
            confirmButtonText: 'Reject',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#C24A4A',
            inputValidator: function (value) {
                if (!value || !value.trim()) return 'A reason is required.';
                if (value.length > 500) return 'At most 500 characters.';
                return null;
            }
        });
        if (!answer.isConfirmed) return;
        run('Rejecting...', function () { return postJson('/Outreach/AxPostRejectOutcome', { id: id, reason: answer.value.trim() }); });
    };

    window.saveReviewers = function () {
        var ids = [];
        document.querySelectorAll('.reviewer-box').forEach(function (box) {
            if (box.checked) ids.push(box.value);
        });
        run('Saving...', function () { return postJson('/Outreach/AxPostSaveOutcomeReviewers', { userIds: ids }); });
    };
})();

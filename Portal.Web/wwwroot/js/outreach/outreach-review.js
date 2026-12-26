/**
 * Cold email outreach: Review queue (task 15.1). Approve and Edit post to the same endpoints as
 * the prospect page, which run every approval check again. Skip is a plain link.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';

    function root() { return document.getElementById('oxReview'); }

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    function listHtml(items) {
        return '<ul style="text-align:left;margin:8px 0 0 18px;">' +
            items.map(function (item) { return '<li>' + escapeHtml(item) + '</li>'; }).join('') + '</ul>';
    }

    async function postJson(url, payload) {
        var response = await fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
            body: JSON.stringify(payload)
        });
        return await response.json();
    }

    window.oxReviewApprove = async function () {
        var section = root();
        var button = section.querySelector('[data-problems]');
        var problems = JSON.parse(button.getAttribute('data-problems') || '[]');
        if (problems.length > 0) {
            // Always clickable: the click explains what blocks approval instead of doing nothing.
            Swal.fire({ icon: 'warning', title: 'This email cannot be approved yet', html: listHtml(problems), confirmButtonColor: BLUE });
            return;
        }

        BlockUI.show('Approving...');
        try {
            var result = await postJson('/Outreach/AxPostApproveOutreachMessage', {
                messageId: Number(section.dataset.messageId),
                rowVersion: section.dataset.rowVersion
            });
            BlockUI.hide();
            if (result.success) {
                // An approved email leaves the queue, so the next one takes its place.
                await Swal.fire({ icon: 'success', title: 'Approved', text: 'Moving to the next email.', timer: 1200, showConfirmButton: false });
                window.location.href = section.dataset.nextUrl;
            } else {
                // The checks ran again on the server; the email stays in view with each unmet condition (R10.7).
                Swal.fire({ icon: 'warning', title: 'Not approved', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: BLUE })
                    .then(function () { window.location.href = section.dataset.currentUrl; });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    };

    window.oxReviewSetAutoApprove = async function (campaignId, turnOn) {
        var answer = await Swal.fire({
            title: turnOn ? 'Switch on auto-approve?' : 'Switch off auto-approve?',
            html: turnOn
                ? 'Clean first emails of this campaign will be approved without you. Every check of a manual approval still has to pass, and the compliance policy of the market must be approved.'
                : 'Emails that were approved automatically and are not sending yet go back to Draft and need your approval again.',
            icon: turnOn ? 'warning' : 'question',
            showCancelButton: true,
            confirmButtonText: turnOn ? 'Switch on' : 'Switch off',
            cancelButtonText: 'Cancel',
            confirmButtonColor: turnOn ? '#C24A4A' : BLUE
        });
        if (!answer.isConfirmed) return;

        BlockUI.show('Saving...');
        try {
            var result = await postJson('/Outreach/AxPostSetAutoApprove', { campaignId: campaignId, isOn: turnOn });
            BlockUI.hide();
            if (result.success) {
                await Swal.fire({ icon: 'success', title: 'Done', text: result.message, confirmButtonColor: BLUE });
                window.location.reload();
            } else {
                Swal.fire({ icon: 'error', title: 'Error', text: result.message, confirmButtonColor: BLUE });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    };

    window.oxReviewEdit = function () {
        document.getElementById('oxReviewPreview').style.display = 'none';
        document.getElementById('oxReviewActions').style.display = 'none';
        document.getElementById('oxReviewEdit').style.display = '';
        document.getElementById('oxSubject').focus();
    };

    window.oxReviewCancelEdit = function () {
        document.getElementById('oxReviewEdit').style.display = 'none';
        document.getElementById('oxReviewPreview').style.display = '';
        document.getElementById('oxReviewActions').style.display = '';
    };

    window.oxReviewSaveEdit = async function () {
        var section = root();
        var subject = document.getElementById('oxSubject').value;
        var body = document.getElementById('oxBody').value;
        if (!subject.trim() || !body.trim()) {
            Swal.fire({ icon: 'warning', title: 'Missing text', text: 'The subject and the body are both required.', confirmButtonColor: BLUE });
            return;
        }

        BlockUI.show('Saving...');
        try {
            var result = await postJson('/Outreach/AxPostSaveOutreachDraft', {
                messageId: Number(section.dataset.messageId),
                rowVersion: section.dataset.rowVersion,
                subject: subject,
                body: body
            });
            BlockUI.hide();
            if (result.success) {
                // Back to the same message, with the new preview and checks (R10.9).
                await Swal.fire({ icon: 'success', title: 'Saved', text: 'Check the preview, then approve.', confirmButtonColor: BLUE });
                window.location.href = section.dataset.currentUrl;
            } else {
                Swal.fire({ icon: 'warning', title: 'Not saved', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: BLUE });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    };
})();

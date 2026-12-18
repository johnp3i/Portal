/**
 * Cold email outreach: follow-up review (task 22.1, mockup tab 14). The two confirmations are
 * ticked once and kept while the operator moves between this campaign's follow-ups (Approve and
 * next, Skip); arriving from any other page clears them. The server requires both on every
 * approval and checks everything again. Edit uses the same endpoint as the first-email queue.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';

    function confirmBox() { return document.getElementById('fuConfirm'); }
    function section() { return document.getElementById('oxFollowUp'); }
    function storageKey() { return 'oxFuConfirm:' + confirmBox().dataset.campaignId; }
    function synced() { return document.getElementById('fuSynced'); }
    function recorded() { return document.getElementById('fuRecorded'); }
    function isReady() { return synced().checked && recorded().checked; }

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    async function postJson(url, payload) {
        var response = await fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
            body: JSON.stringify(payload)
        });
        return await response.json();
    }

    /** True when the previous page was this campaign's follow-up review (moving through the queue). */
    function cameFromThisQueue() {
        try {
            if (!document.referrer) return false;
            var previous = new URL(document.referrer);
            return previous.origin === window.location.origin
                && previous.pathname.toLowerCase() === window.location.pathname.toLowerCase();
        } catch (e) {
            return false;
        }
    }

    window.oxFuToggle = function () {
        var button = document.getElementById('fuApprove');
        if (button) {
            button.classList.toggle('btn-primary', isReady());
            button.classList.toggle('btn-secondary', !isReady());
        }
        if (isReady()) sessionStorage.setItem(storageKey(), '1');
        else sessionStorage.removeItem(storageKey());
    };

    function init() {
        if (!confirmBox()) return;
        if (cameFromThisQueue() && sessionStorage.getItem(storageKey()) === '1') {
            synced().checked = true;
            recorded().checked = true;
        } else {
            sessionStorage.removeItem(storageKey());
        }
        window.oxFuToggle();
    }
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
    else init();

    window.oxFuApprove = async function () {
        var root = section();
        var button = document.getElementById('fuApprove');
        var problems = JSON.parse(button.getAttribute('data-problems') || '[]');
        if (problems.length > 0) {
            Swal.fire({
                icon: 'warning', title: 'This follow-up cannot be approved',
                html: '<ul style="text-align:left;margin:8px 0 0 18px;">' + problems.map(function (p) { return '<li>' + escapeHtml(p) + '</li>'; }).join('') + '</ul>',
                confirmButtonColor: BLUE
            });
            return;
        }
        if (!isReady()) {
            Swal.fire({
                icon: 'warning', title: 'Confirm the mailbox first',
                html: 'Tick both confirmations before approving a follow-up:<br>the mailbox is synchronised, and replies, bounces and opt-outs are recorded.',
                confirmButtonColor: BLUE
            }).then(function () { confirmBox().scrollIntoView({ behavior: 'smooth' }); });
            return;
        }

        var answer = await Swal.fire({
            title: 'Approve this follow-up?',
            html: 'It is sent today within the send window and daily limit.<br>If it is not sent by 23:59:59, it returns to Due for review.',
            icon: 'question', showCancelButton: true, confirmButtonText: 'Approve', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (!answer.isConfirmed) return;

        BlockUI.show('Approving...');
        try {
            var result = await postJson('/Outreach/AxPostApproveFollowUp', {
                messageId: Number(root.dataset.messageId),
                rowVersion: root.dataset.rowVersion,
                isMailboxSynchronised: synced().checked,
                isOutcomesRecorded: recorded().checked
            });
            BlockUI.hide();
            if (result.success) {
                await Swal.fire({ icon: 'success', title: 'Approved', text: 'Your two confirmations are recorded with the approval. Moving to the next follow-up.', timer: 1500, showConfirmButton: false });
                window.location.href = root.dataset.nextUrl;
            } else {
                Swal.fire({ icon: 'warning', title: 'Not approved', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: BLUE })
                    .then(function () { window.location.href = root.dataset.currentUrl; });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    };

    window.oxFuEdit = function () {
        document.getElementById('oxFuPreview').style.display = 'none';
        document.getElementById('oxFuActions').style.display = 'none';
        document.getElementById('oxFuEdit').style.display = '';
        document.getElementById('oxBody').focus();
    };

    window.oxFuCancelEdit = function () {
        document.getElementById('oxFuEdit').style.display = 'none';
        document.getElementById('oxFuPreview').style.display = '';
        document.getElementById('oxFuActions').style.display = '';
    };

    window.oxFuSaveEdit = async function () {
        var root = section();
        var subject = document.getElementById('oxSubject').value;
        var body = document.getElementById('oxBody').value;
        if (!subject.trim() || !body.trim()) {
            Swal.fire({ icon: 'warning', title: 'Missing text', text: 'The subject and the body are both required.', confirmButtonColor: BLUE });
            return;
        }

        BlockUI.show('Saving...');
        try {
            var result = await postJson('/Outreach/AxPostSaveOutreachDraft', {
                messageId: Number(root.dataset.messageId), rowVersion: root.dataset.rowVersion, subject: subject, body: body
            });
            BlockUI.hide();
            if (result.success) {
                await Swal.fire({ icon: 'success', title: 'Saved', text: 'Check the preview, then approve.', confirmButtonColor: BLUE });
                window.location.href = root.dataset.currentUrl;
            } else {
                Swal.fire({ icon: 'warning', title: 'Not saved', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: BLUE });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    };
})();

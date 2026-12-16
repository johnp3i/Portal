/**
 * Cold email outreach: suppression list (task 18.2). Only the Super Admin removal uses AJAX;
 * the list itself is server-rendered from the query string.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2, then reload.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';
    var RED = '#C24A4A';

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    window.oxRemoveSuppression = async function (button) {
        var row = button.closest('tr');
        var id = Number(row.getAttribute('data-suppression-id'));
        var key = row.getAttribute('data-key') || '';

        var answer = await Swal.fire({
            title: 'Remove this suppression entry?',
            html: '<b>' + escapeHtml(key) + '</b> can be emailed again by new campaigns.<br>' +
                'Emails cancelled because of it stay cancelled.<br>' +
                'Only do this when the person has asked to hear from you again.',
            icon: 'warning', input: 'textarea', inputLabel: 'Reason (required, up to 500 characters)',
            inputAttributes: { maxlength: '500', 'aria-label': 'Reason for removing' },
            showCancelButton: true, confirmButtonText: 'Remove entry', cancelButtonText: 'Cancel', confirmButtonColor: RED,
            inputValidator: function (value) {
                var text = (value || '').trim();
                if (!text) return 'Enter a reason.';
                if (text.length > 500) return 'At most 500 characters.';
                return null;
            }
        });
        if (!answer.isConfirmed) return;

        BlockUI.show('Removing...');
        try {
            var response = await fetch('/Outreach/AxPostRemoveSuppression', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
                body: JSON.stringify({ id: id, reason: answer.value.trim() })
            });
            var result = await response.json();
            BlockUI.hide();
            if (result.success) {
                Swal.fire({ icon: 'success', title: 'Removed', text: result.message, confirmButtonColor: BLUE })
                    .then(function () { window.location.reload(); });
            } else {
                Swal.fire({ icon: 'error', title: 'Error', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: BLUE });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    };
})();

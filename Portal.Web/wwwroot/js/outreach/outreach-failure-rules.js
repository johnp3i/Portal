/**
 * Cold email outreach: the failure rules admin screen (Super Admin).
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2, then reload.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function val(id) { var el = document.getElementById(id); return el ? el.value : ''; }
    function set(id, value) { var el = document.getElementById(id); if (el) el.value = value === null || value === undefined ? '' : value; }
    function trimOrNull(id) { var v = val(id).trim(); return v === '' ? null : v; }
    function intOrNull(id) { var v = val(id).trim(); return v === '' ? null : parseInt(v, 10); }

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
                await Swal.fire({ icon: 'success', title: 'Done', text: result.message, confirmButtonColor: BLUE });
                window.location.reload();
            } else {
                Swal.fire({ icon: 'error', title: 'Error', text: result.message || 'Something went wrong. Please try again.', confirmButtonColor: BLUE });
            }
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    }

    window.openRuleModal = function () {
        document.getElementById('ruleModalTitle').textContent = 'Add rule';
        ['ruleId', 'ruleReason', 'ruleEnhanced', 'ruleReply', 'rulePattern'].forEach(function (id) { set(id, ''); });
        set('ruleClass', '1');
        set('ruleRetries', 0);
        set('ruleBackoff', 0);
        set('ruleAction', '0');
        set('rulePriority', 100);
        document.getElementById('ruleHard').checked = false;
        document.getElementById('ruleActive').checked = true;
        document.getElementById('ruleModal').style.display = 'flex';
    };

    window.closeRuleModal = function () {
        document.getElementById('ruleModal').style.display = 'none';
    };

    window.editRule = function (button) {
        var row = button.closest('tr');
        window.openRuleModal();
        document.getElementById('ruleModalTitle').textContent = 'Edit rule';
        set('ruleId', row.getAttribute('data-id'));
        set('ruleReason', row.getAttribute('data-reason'));
        set('ruleEnhanced', row.getAttribute('data-enhanced'));
        set('ruleReply', row.getAttribute('data-reply'));
        set('rulePattern', row.getAttribute('data-pattern'));
        set('ruleClass', row.getAttribute('data-class'));
        set('ruleRetries', row.getAttribute('data-retries'));
        set('ruleBackoff', row.getAttribute('data-backoff'));
        set('ruleAction', row.getAttribute('data-action'));
        set('rulePriority', row.getAttribute('data-priority'));
        document.getElementById('ruleHard').checked = row.getAttribute('data-hard') === '1';
        document.getElementById('ruleActive').checked = row.getAttribute('data-active') === '1';
    };

    window.saveRule = function () {
        post('Saving...', '/Outreach/AxPostSaveFailureRule', {
            id: parseInt(val('ruleId') || '0', 10),
            reasonName: trimOrNull('ruleReason'),
            enhancedStatusCode: trimOrNull('ruleEnhanced'),
            smtpReplyCode: intOrNull('ruleReply'),
            responseTextPattern: trimOrNull('rulePattern'),
            failureClass: parseInt(val('ruleClass'), 10),
            retryCount: parseInt(val('ruleRetries') || '0', 10),
            initialBackoffSeconds: parseInt(val('ruleBackoff') || '0', 10),
            action: parseInt(val('ruleAction'), 10),
            isHardBounce: document.getElementById('ruleHard').checked,
            priority: parseInt(val('rulePriority') || '0', 10),
            isActive: document.getElementById('ruleActive').checked
        });
    };

    window.toggleRule = async function (button) {
        var row = button.closest('tr');
        var isActive = row.getAttribute('data-active') === '1';
        var answer = await Swal.fire({
            title: isActive ? 'Switch this rule off?' : 'Switch this rule on?',
            text: isActive
                ? 'Failures that matched it are classified by the next matching rule, or as unclassified, from the next dispatcher cycle.'
                : 'It applies from the next dispatcher cycle.',
            icon: isActive ? 'warning' : 'question',
            showCancelButton: true,
            confirmButtonText: isActive ? 'Switch off' : 'Switch on',
            cancelButtonText: 'Cancel',
            confirmButtonColor: isActive ? '#C24A4A' : BLUE
        });
        if (!answer.isConfirmed) return;
        post('Saving...', '/Outreach/AxPostSetFailureRuleActive', { id: parseInt(row.getAttribute('data-id'), 10), isActive: !isActive });
    };

    document.addEventListener('keydown', function (event) {
        if (event.key !== 'Escape') return;
        var modal = document.getElementById('ruleModal');
        if (modal && modal.style.display === 'flex') modal.style.display = 'none';
    });
})();

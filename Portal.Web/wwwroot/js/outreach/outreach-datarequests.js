/**
 * Cold email outreach: Data requests (task 25.1, mockup tab 17). Export, record an objection, erase
 * (two confirmations, the second needs the address typed), retention holds and the retention switch.
 * The server checks every rule again. Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2.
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

    function subjectOf(button) {
        var card = button.closest('.ox-subject');
        return { id: parseInt(card.dataset.prospectId, 10), address: card.dataset.address || '' };
    }

    /** POST JSON with BlockUI; returns the parsed reply, or null after showing the error. */
    async function post(url, payload, blockMessage) {
        BlockUI.show(blockMessage);
        try {
            var response = await fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
                body: JSON.stringify(payload)
            });
            var data = await response.json();
            BlockUI.hide();
            return data;
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ title: 'Error', text: 'An unexpected error occurred. Nothing was changed. Please try again.', icon: 'error', confirmButtonColor: BLUE });
            return null;
        }
    }

    function failed(message) {
        return Swal.fire({ title: 'Not done', text: message || 'Something went wrong.', icon: 'error', confirmButtonColor: BLUE });
    }

    window.oxExportSubject = async function (button) {
        var subject = subjectOf(button);
        var answer = await Swal.fire({
            title: 'Export data?',
            html: 'A file with this prospect\'s data, emails and activity.<br>It contains no password, ciphertext or token.<br>The export is recorded with a request reference.',
            icon: 'question', showCancelButton: true, confirmButtonText: 'Download', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (!answer.isConfirmed) return;

        var data = await post('/Outreach/AxPostExportSubjectData', { prospectId: subject.id }, 'Preparing the export...');
        if (!data) return;
        if (!data.success) { failed(data.message); return; }

        var blob = new Blob([data.content], { type: 'application/json' });
        var link = document.createElement('a');
        link.href = URL.createObjectURL(blob);
        link.download = data.fileName;
        document.body.appendChild(link);
        link.click();
        document.body.removeChild(link);
        URL.revokeObjectURL(link.href);
        Swal.fire({ title: 'Exported', text: 'The file was downloaded and the export was recorded as ' + data.reference + '.', icon: 'success', confirmButtonColor: BLUE });
    };

    window.oxRecordObjection = async function (button) {
        var subject = subjectOf(button);
        var answer = await Swal.fire({
            title: 'Record an objection?',
            html: escapeHtml(subject.address) + ' goes on the suppression list.<br>Every email not yet sent to it is cancelled in the same step.',
            icon: 'warning', showCancelButton: true, confirmButtonText: 'Record objection', cancelButtonText: 'Cancel', confirmButtonColor: RED
        });
        if (!answer.isConfirmed) return;

        var data = await post('/Outreach/AxPostRecordObjection', { prospectId: subject.id }, 'Recording the objection...');
        if (!data) return;
        if (!data.success) { failed(data.message); return; }

        Swal.fire({
            title: 'Objection recorded',
            text: 'The address is suppressed and ' + data.cancelled + ' unsent email(s) were cancelled. Reference ' + data.reference + '.',
            icon: 'success', confirmButtonColor: BLUE
        }).then(function () { window.location.reload(); });
    };

    window.oxEraseProspect = async function (button) {
        var subject = subjectOf(button);
        var first = await Swal.fire({
            title: 'Erase this prospect?',
            html: 'Name, address, phone, website, notes and the content of the emails are wiped for good.<br>'
                + 'The address stays on the suppression list so it is never contacted again.<br>'
                + 'Results and counts stay as anonymous facts.',
            icon: 'warning', showCancelButton: true, confirmButtonText: 'Continue', cancelButtonText: 'Cancel', confirmButtonColor: RED
        });
        if (!first.isConfirmed) return;

        var second = await Swal.fire({
            title: 'Type the address to confirm',
            input: 'text',
            inputPlaceholder: subject.address,
            showCancelButton: true, confirmButtonText: 'Erase for good', cancelButtonText: 'Cancel', confirmButtonColor: RED,
            inputValidator: function (value) {
                return (value || '').trim().toLowerCase() === subject.address.trim().toLowerCase() ? null : 'The address does not match.';
            }
        });
        if (!second.isConfirmed) return;

        var data = await post('/Outreach/AxPostEraseProspect', { prospectId: subject.id, typedAddress: second.value }, 'Erasing...');
        if (!data) return;
        if (!data.success) { failed(data.message); return; }

        Swal.fire({
            title: 'Erased',
            text: 'The prospect was anonymised in one step and the request was recorded as ' + data.reference + '. If anything had failed, nothing would have changed.',
            icon: 'success', confirmButtonColor: BLUE
        }).then(function () { window.location.href = '/Outreach/DataRequests'; });
    };

    window.oxSetHold = async function (prospectId, isHold) {
        var data = await post('/Outreach/AxPostSetRetentionHold', { prospectId: prospectId, isHold: isHold }, 'Saving...');
        if (!data) return;
        if (!data.success) { failed(data.message); return; }
        Swal.fire({ title: isHold ? 'Retention hold set' : 'Retention hold removed', text: isHold
            ? 'The retention job skips this prospect until the hold is removed. Logged with your name.'
            : 'The prospect is subject to retention again.', icon: 'success', confirmButtonColor: BLUE })
            .then(function () { window.location.reload(); });
    };

    window.oxSetRetention = async function (isEnforced, dueCount) {
        var answer = await Swal.fire(isEnforced ? {
            title: 'Switch on the retention job?',
            html: 'From the next daily run the ' + (dueCount || 0) + ' prospect(s) listed below, and any that become due, are anonymised.<br>'
                + 'This cannot be undone. The suppression entries stay and all counts stay.',
            icon: 'warning', showCancelButton: true, confirmButtonText: 'Switch on', cancelButtonText: 'Cancel', confirmButtonColor: RED
        } : {
            title: 'Back to preview mode?',
            text: 'The job will only list and audit what it would anonymise. Nothing is anonymised.',
            icon: 'question', showCancelButton: true, confirmButtonText: 'Back to preview', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
        });
        if (!answer.isConfirmed) return;

        var data = await post('/Outreach/AxPostSetRetentionEnforcement', { isEnforced: isEnforced }, 'Saving...');
        if (!data) return;
        if (!data.success) { failed(data.message); return; }
        Swal.fire({ title: isEnforced ? 'Retention is on' : 'Preview mode', text: isEnforced
            ? 'The job anonymises what is due at each daily run and audits every record.'
            : 'Nothing is anonymised until it is switched on again.', icon: 'success', confirmButtonColor: BLUE })
            .then(function () { window.location.reload(); });
    };
})();

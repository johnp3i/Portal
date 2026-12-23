/**
 * Cold email outreach: sender accounts and outreach profiles.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2.
 * Passwords are only ever sent, never read back.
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

    async function getJson(url) {
        var response = await fetch(url, { headers: { 'Accept': 'application/json' } });
        return await response.json();
    }

    function val(id) { var el = document.getElementById(id); return el ? el.value : ''; }
    function set(id, value) { var el = document.getElementById(id); if (el) el.value = value === null || value === undefined ? '' : value; }
    function trimOrNull(id) { var v = val(id).trim(); return v === '' ? null : v; }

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

    function ok(text) { return fire({ icon: 'success', title: 'Done', text: text, confirmButtonColor: '#0D5EA6' }); }
    function err(text) { return fire({ icon: 'error', title: 'Error', text: text || 'Something went wrong. Please try again.', confirmButtonColor: '#0D5EA6' }); }

    async function run(message, action, reloadOnSuccess) {
        BlockUI.show(message);
        try {
            var result = await action();
            BlockUI.hide();
            if (result.success) {
                ok(result.message).then(function () { if (reloadOnSuccess) window.location.reload(); });
            } else {
                err(result.message);
            }
            return result;
        } catch (e) {
            BlockUI.hide();
            err('An unexpected error occurred.');
            return null;
        }
    }

    /** Asks for a 1 to 500 character reason, as the service requires. */
    async function askReason(title, text, confirmText, confirmColor) {
        var answer = await fire({
            title: title,
            text: text,
            input: 'textarea',
            inputLabel: 'Reason',
            inputAttributes: { maxlength: 500, 'aria-label': 'Reason' },
            showCancelButton: true,
            confirmButtonText: confirmText,
            cancelButtonText: 'Cancel',
            confirmButtonColor: confirmColor,
            inputValidator: function (value) {
                if (!value || !value.trim()) return 'A reason is required.';
                if (value.length > 500) return 'At most 500 characters.';
                return null;
            }
        });
        return answer.isConfirmed ? answer.value.trim() : null;
    }

    // ------------------------------------------------------------------ sender accounts

    function daysMask() {
        var mask = 0;
        document.querySelectorAll('#senderDays input[type="checkbox"]').forEach(function (box) {
            if (box.checked) mask |= parseInt(box.value, 10);
        });
        return mask;
    }

    function setDaysMask(mask) {
        document.querySelectorAll('#senderDays input[type="checkbox"]').forEach(function (box) {
            box.checked = (mask & parseInt(box.value, 10)) !== 0;
        });
    }

    window.openSenderModal = function () {
        document.getElementById('senderModalTitle').textContent = 'Add sender account';
        ['senderId', 'senderDisplayName', 'senderFrom', 'senderReplyTo', 'senderHost', 'senderUsername', 'senderPassword', 'senderSignature']
            .forEach(function (id) { set(id, ''); });
        set('senderPort', 587);
        set('senderSecurity', '2');
        set('senderTimeZone', 'Europe/London');
        set('senderWindowStart', '09:00');
        set('senderWindowEnd', '16:00');
        set('senderDailyCap', 5);
        setDaysMask(31);
        document.getElementById('senderDailyCap').disabled = false;
        document.getElementById('senderPasswordHint').textContent = 'Write-only. Never displayed or logged.';
        document.getElementById('senderModal').style.display = 'flex';
        if (window.rmOnSenderModalOpen) window.rmOnSenderModalOpen(null);
    };

    window.closeSenderModal = function () {
        set('senderPassword', '');
        set('rmPassword', '');
        document.getElementById('senderModal').style.display = 'none';
    };

    window.editSender = async function (id) {
        BlockUI.show('Loading...');
        try {
            var result = await getJson('/Outreach/AxGetSenderAccount?id=' + encodeURIComponent(id));
            BlockUI.hide();
            if (!result.success) { err(result.message); return; }
            var d = result.data;
            window.openSenderModal();
            document.getElementById('senderModalTitle').textContent = 'Edit sender account';
            set('senderId', d.id);
            set('senderDisplayName', d.displayName);
            set('senderFrom', d.fromAddress);
            set('senderReplyTo', d.replyToAddress);
            set('senderHost', d.host);
            set('senderPort', d.port);
            set('senderSecurity', String(d.securityMode));
            set('senderUsername', d.username);
            set('senderTimeZone', d.timeZoneId);
            set('senderWindowStart', d.windowStart);
            set('senderWindowEnd', d.windowEnd);
            set('senderDailyCap', d.dailyCap);
            set('senderSignature', d.signature);
            setDaysMask(d.sendDaysMask);
            document.getElementById('senderPasswordHint').textContent = d.hasPassword
                ? 'Leave empty to keep the stored password. Write-only.'
                : 'No password stored. Enter it to send from this account.';
            window.rmOnSenderModalOpen(d.id);
        } catch (e) {
            BlockUI.hide();
            err('An unexpected error occurred.');
        }
    };

    window.saveSender = async function () {
        var id = val('senderId');
        var payload = {
            id: id ? parseInt(id, 10) : null,
            displayName: trimOrNull('senderDisplayName'),
            fromAddress: trimOrNull('senderFrom'),
            replyToAddress: trimOrNull('senderReplyTo'),
            host: trimOrNull('senderHost'),
            port: parseInt(val('senderPort') || '0', 10),
            securityMode: parseInt(val('senderSecurity'), 10),
            username: trimOrNull('senderUsername'),
            password: val('senderPassword') === '' ? null : val('senderPassword'),
            timeZoneId: trimOrNull('senderTimeZone'),
            sendDaysMask: daysMask(),
            windowStart: val('senderWindowStart'),
            windowEnd: val('senderWindowEnd'),
            dailyCap: parseInt(val('senderDailyCap') || '0', 10),
            signature: val('senderSignature')
        };

        if (!id && !payload.password) {
            fire({ icon: 'warning', title: 'Validation', text: 'Enter the mailbox password.', confirmButtonColor: '#0D5EA6' });
            return;
        }

        var result = await run('Saving...', function () { return postJson('/Outreach/AxPostSaveSenderAccount', payload); }, true);
        if (result && result.success) window.closeSenderModal();
    };

    window.testSender = function (id) {
        run('Testing the connection (up to 30 seconds)...', function () {
            return postJson('/Outreach/AxPostTestSenderAccount', { id: id });
        }, true);
    };

    window.approveSender = async function (id) {
        var confirm = await fire({
            title: 'Approve this sender account?',
            text: 'Approved accounts can send approved emails within their daily cap and send window.',
            icon: 'question',
            showCancelButton: true,
            confirmButtonText: 'Approve',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#0D5EA6'
        });
        if (!confirm.isConfirmed) return;
        run('Approving...', function () { return postJson('/Outreach/AxPostApproveSenderAccount', { id: id }); }, true);
    };

    window.pauseSender = async function (id) {
        var reason = await askReason('Pause this sender account?',
            'Its Approved and Queued emails are cancelled. Mail already submitted to the mail server is not recalled.',
            'Pause and cancel unsent', '#C24A4A');
        if (reason === null) return;
        run('Pausing...', function () { return postJson('/Outreach/AxPostPauseSenderAccount', { id: id, reason: reason }); }, true);
    };

    window.resumeSender = async function (id) {
        var reason = await askReason('Resume this sender account?',
            'The failure counter is reset. Cancelled emails are not restored; approve them again if needed.',
            'Resume', '#0D5EA6');
        if (reason === null) return;
        run('Resuming...', function () { return postJson('/Outreach/AxPostResumeSenderAccount', { id: id, reason: reason }); }, true);
    };

    // ------------------------------------------------------------------ reply mailbox (phase D)

    function rmMode() {
        var checked = document.querySelector('input[name="rmMode"]:checked');
        return checked ? parseInt(checked.value, 10) : 0;
    }

    window.rmModeChanged = function () {
        var mode = rmMode();
        document.getElementById('rmNoteNone').style.display = mode === 0 ? '' : 'none';
        document.getElementById('rmNoteSame').style.display = mode === 1 ? '' : 'none';
        document.getElementById('rmNoteSeparate').style.display = mode === 2 ? '' : 'none';
        document.getElementById('rmFields').style.display = mode === 0 ? 'none' : 'grid';
        document.querySelectorAll('#rmFields .rm-separate').forEach(function (el) {
            el.style.display = mode === 2 ? '' : 'none';
        });
        var test = document.getElementById('rmTestButton');
        if (test) test.style.display = mode === 0 ? 'none' : '';
        var approve = document.getElementById('rmApproveButton');
        if (approve) approve.style.display = mode === 0 ? 'none' : '';
    };

    function setRmMode(mode) {
        var radio = document.querySelector('input[name="rmMode"][value="' + mode + '"]');
        if (radio) radio.checked = true;
        window.rmModeChanged();
    }

    function resetReplyMailboxForm() {
        ['rmHost', 'rmReplyAddress', 'rmUsername', 'rmPassword'].forEach(function (id) { set(id, ''); });
        set('rmPort', 993);
        set('rmSecurity', '1');
        set('rmFolder', 'INBOX');
        document.getElementById('rmBounce').checked = false;
        document.getElementById('rmPasswordHint').textContent = 'Write-only. Never displayed or logged.';
        document.getElementById('rmStatusLine').textContent = '';
        setRmMode(0);
    }

    function showReplyMailboxSection(senderId) {
        document.getElementById('replyMailboxLocked').style.display = senderId ? 'none' : '';
        document.getElementById('replyMailboxBody').style.display = senderId ? '' : 'none';
    }

    function renderReplyMailboxStatus(d) {
        var line = document.getElementById('rmStatusLine');
        if (!d || !d.exists || d.mode === 0) { line.textContent = ''; return; }
        var parts = ['Status: ' + d.statusLabel];
        if (d.lastTestAtUtc) parts.push('last test ' + (d.isTestPassed ? 'passed' : 'not valid for the current settings') + ' (' + d.lastTestAtUtc + ' UTC)');
        else parts.push('not tested yet');
        if (d.lastReadAtUtc) parts.push('last read ' + d.lastReadAtUtc + ' UTC');
        if (d.lastError) parts.push(d.lastError);
        line.textContent = parts.join(' · ');
    }

    async function loadReplyMailbox(senderId) {
        resetReplyMailboxForm();
        showReplyMailboxSection(senderId);
        if (!senderId) return;
        var result = await getJson('/Outreach/AxGetReplyMailbox?senderAccountId=' + encodeURIComponent(senderId));
        if (!result.success) { err(result.message); return; }
        var d = result.data;
        if (!d.exists) return;
        setRmMode(d.mode);
        if (d.mode === 0) return;
        set('rmHost', d.imapHost);
        set('rmPort', d.imapPort);
        set('rmSecurity', String(d.securityMode));
        set('rmFolder', d.folderName);
        set('rmReplyAddress', d.replyAddress);
        set('rmUsername', d.username);
        document.getElementById('rmBounce').checked = !!d.isBounceAddress;
        document.getElementById('rmPasswordHint').textContent = d.hasPassword
            ? 'Leave empty to keep the stored password. Write-only.'
            : 'No password stored.';
        renderReplyMailboxStatus(d);
    }

    // The sender modal calls this when it opens (create: no id, edit: the id).
    window.rmOnSenderModalOpen = function (senderId) {
        loadReplyMailbox(senderId || null).catch(function () { err('The reply mailbox could not be loaded.'); });
    };

    function rmSenderId() {
        var id = val('senderId');
        return id ? parseInt(id, 10) : 0;
    }

    window.saveReplyMailbox = async function () {
        var mode = rmMode();
        var payload = {
            senderAccountId: rmSenderId(),
            mode: mode,
            imapHost: trimOrNull('rmHost'),
            imapPort: parseInt(val('rmPort') || '0', 10),
            securityMode: parseInt(val('rmSecurity'), 10),
            folderName: trimOrNull('rmFolder'),
            replyAddress: trimOrNull('rmReplyAddress'),
            username: trimOrNull('rmUsername'),
            password: val('rmPassword') === '' ? null : val('rmPassword'),
            isBounceAddress: document.getElementById('rmBounce').checked
        };
        var result = await run('Saving...', function () { return postJson('/Outreach/AxPostSaveReplyMailbox', payload); }, false);
        if (result && result.success) {
            set('rmPassword', '');
            await loadReplyMailbox(payload.senderAccountId);
        }
    };

    window.testReplyMailbox = async function () {
        var senderId = rmSenderId();
        var result = await run('Testing the reply mailbox (up to 30 seconds)...', function () {
            return postJson('/Outreach/AxPostTestReplyMailbox', { id: senderId });
        }, false);
        if (result !== null) await loadReplyMailbox(senderId);
    };

    window.approveReplyMailbox = async function () {
        var confirm = await fire({
            title: 'Approve this reply mailbox?',
            text: 'Approved mailboxes are read for replies and bounces to our emails. Nothing else in the mailbox is touched.',
            icon: 'question',
            showCancelButton: true,
            confirmButtonText: 'Approve',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#0D5EA6'
        });
        if (!confirm.isConfirmed) return;
        var senderId = rmSenderId();
        var result = await run('Approving...', function () {
            return postJson('/Outreach/AxPostApproveReplyMailbox', { id: senderId });
        }, false);
        if (result !== null) await loadReplyMailbox(senderId);
    };

    // ------------------------------------------------------------------ outreach profiles

    var profileFields = ['profileId', 'profileName', 'profilePlatform', 'profileProductUrl', 'profileLegalEntity', 'profileJurisdiction',
        'profileOffice', 'profilePrivacyUrl', 'profileContactEmail', 'profileOptOutBase', 'profileOptOutWording'];

    window.openProfileModal = function () {
        document.getElementById('profileModalTitle').textContent = 'Add outreach profile';
        profileFields.forEach(function (id) { set(id, ''); });
        set('profileOptOutWording', 'To stop receiving these emails, use the link or simply reply to this email.');
        document.getElementById('profileModal').style.display = 'flex';
    };

    window.closeProfileModal = function () {
        document.getElementById('profileModal').style.display = 'none';
    };

    /** Opens the profile editor; with focusFieldId, the cursor goes straight to that field. */
    window.editProfile = async function (id, focusFieldId) {
        BlockUI.show('Loading...');
        try {
            var result = await getJson('/Outreach/AxGetOutreachProfile?id=' + encodeURIComponent(id));
            BlockUI.hide();
            if (!result.success) { err(result.message); return; }
            var d = result.data;
            window.openProfileModal();
            document.getElementById('profileModalTitle').textContent = 'Edit outreach profile';
            set('profileId', d.id);
            set('profileName', d.profileName);
            set('profilePlatform', d.platformName);
            set('profileProductUrl', d.productUrl);
            set('profileLegalEntity', d.legalEntityName);
            set('profileJurisdiction', d.registrationJurisdiction);
            set('profileOffice', d.registeredOfficeAddress);
            set('profilePrivacyUrl', d.privacyNoticeUrl);
            set('profileContactEmail', d.contactEmail);
            set('profileOptOutBase', d.optOutBaseUrl);
            set('profileOptOutWording', d.optOutWording);
            if (focusFieldId) {
                var field = document.getElementById(focusFieldId);
                if (field) {
                    field.focus();
                    field.scrollIntoView({ block: 'center' });
                }
            }
        } catch (e) {
            BlockUI.hide();
            err('An unexpected error occurred.');
        }
    };

    window.saveProfile = async function () {
        var id = val('profileId');
        var payload = {
            id: id ? parseInt(id, 10) : null,
            profileName: trimOrNull('profileName'),
            platformName: trimOrNull('profilePlatform'),
            productUrl: trimOrNull('profileProductUrl'),
            legalEntityName: trimOrNull('profileLegalEntity'),
            registrationJurisdiction: trimOrNull('profileJurisdiction'),
            registeredOfficeAddress: trimOrNull('profileOffice'),
            privacyNoticeUrl: trimOrNull('profilePrivacyUrl'),
            contactEmail: trimOrNull('profileContactEmail'),
            optOutBaseUrl: trimOrNull('profileOptOutBase'),
            optOutWording: trimOrNull('profileOptOutWording')
        };

        var result = await run('Saving...', function () { return postJson('/Outreach/AxPostSaveOutreachProfile', payload); }, true);
        if (result && result.success) window.closeProfileModal();
    };

    document.addEventListener('keydown', function (event) {
        if (event.key !== 'Escape') return;
        ['senderModal', 'profileModal'].forEach(function (id) {
            var modal = document.getElementById(id);
            if (modal && modal.style.display === 'flex') modal.style.display = 'none';
        });
    });
})();

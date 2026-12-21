/**
 * Cold email outreach: Super Admin administration (sender accounts waiting for approval,
 * compliance policies, live settings and the platform pause).
 * Business grants are records in [outreach].[BusinessEnhancedModule] and are not edited here.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2, then reload.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';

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

    /** Escaped text with each sentence on its own line, as in the other outreach dialogs. */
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

    function err(text) {
        return fire({ icon: 'error', title: 'Error', text: text || 'Something went wrong. Please try again.', confirmButtonColor: BLUE });
    }

    async function run(blockMessage, url, payload) {
        BlockUI.show(blockMessage);
        try {
            var result = await postJson(url, payload);
            BlockUI.hide();
            if (result.success) {
                fire({ icon: 'success', title: 'Done', text: result.message || 'Saved.', confirmButtonColor: BLUE })
                    .then(function () { window.location.reload(); });
            } else {
                err(result.message);
            }
        } catch (e) {
            BlockUI.hide();
            err('An unexpected error occurred.');
        }
    }

    var MAX_POLICY_TEXT = 1000;
    var MARKETS = window.oxMarkets || [];

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    /** The create or edit form of a policy; values are escaped. */
    function policyForm(market, refs, note, canChooseMarket) {
        var style = 'width:100%;padding:10px 12px;border:1.5px solid rgba(13,94,166,.15);border-radius:10px;font-size:14px;font-family:inherit;';
        var label = 'display:block;font-size:11px;font-weight:800;letter-spacing:.06em;text-transform:uppercase;color:#73889A;margin:12px 0 6px;';
        var html = '<div style="text-align:left;">';
        if (canChooseMarket) {
            html += '<label for="oxPolicyMarket" style="' + label + 'margin-top:0;">Market</label><select id="oxPolicyMarket" style="' + style + '">';
            MARKETS.forEach(function (item) { html += '<option value="' + escapeHtml(item.code) + '"' + (item.code === market ? ' selected' : '') + '>' + escapeHtml(item.name) + ' (' + escapeHtml(item.code) + ')</option>'; });
            html += '</select>';
        }
        html += '<label for="oxPolicyRefs" style="' + label + '">Document references (needed to approve)</label>' +
            '<textarea id="oxPolicyRefs" rows="4" maxlength="' + MAX_POLICY_TEXT + '" style="' + style + '" placeholder="Legitimate interests assessment, legal opinion, privacy notice">' + escapeHtml(refs) + '</textarea>' +
            '<label for="oxPolicyNote" style="' + label + '">Note (optional)</label>' +
            '<textarea id="oxPolicyNote" rows="2" maxlength="' + MAX_POLICY_TEXT + '" style="' + style + '">' + escapeHtml(note) + '</textarea></div>';
        return html;
    }

    function readPolicyForm(withMarket) {
        var refs = document.getElementById('oxPolicyRefs').value.trim();
        var note = document.getElementById('oxPolicyNote').value.trim();
        if (refs.length > MAX_POLICY_TEXT || note.length > MAX_POLICY_TEXT) {
            Swal.showValidationMessage('Each field can have at most ' + MAX_POLICY_TEXT + ' characters.');
            return false;
        }
        return {
            market: withMarket ? document.getElementById('oxPolicyMarket').value : null,
            refs: refs === '' ? null : refs,
            note: note === '' ? null : note
        };
    }

    window.oxAdmin = {
        approveSender: function (businessId, senderAccountId) {
            fire({
                title: 'Approve this sender account?',
                text: 'It becomes Active and can be used by the campaigns of its business.',
                icon: 'question', showCancelButton: true, confirmButtonText: 'Approve', cancelButtonText: 'Cancel', confirmButtonColor: BLUE
            }).then(function (answer) {
                if (answer.isConfirmed)
                    run('Approving...', '/Admin/Outreach/ApproveSender', { businessId: businessId, senderAccountId: senderAccountId });
            });
        },

        // ---- compliance policies (R32): the server checks every rule again
        newPolicy: async function (businessId, button) {
            var answer = await Swal['fire']({
                title: 'New compliance policy',
                html: policyForm('UK', '', '', true) +
                    '<div style="font-size:13px;color:#5E7385;margin-top:10px;">For ' + escapeHtml(button.getAttribute('data-business-name')) +
                    '. It starts as Draft; nothing real is sent to the market until a policy is approved. A market that already has a policy gets the next version.</div>',
                showCancelButton: true, confirmButtonText: 'Create draft', cancelButtonText: 'Cancel', confirmButtonColor: BLUE,
                focusConfirm: false,
                preConfirm: function () { return readPolicyForm(true); }
            });
            if (!answer.isConfirmed) return;
            run('Creating...', '/Admin/Outreach/CreatePolicy', {
                businessId: businessId, marketCode: answer.value.market, documentRefs: answer.value.refs, note: answer.value.note
            });
        },

        editPolicy: async function (button) {
            var row = button.closest('tr');
            var answer = await Swal['fire']({
                title: 'Edit draft policy · ' + row.dataset.market + ' v' + row.dataset.version,
                html: policyForm(row.dataset.market, row.dataset.refs || '', row.dataset.note || '', false),
                showCancelButton: true, confirmButtonText: 'Save', cancelButtonText: 'Cancel', confirmButtonColor: BLUE,
                focusConfirm: false,
                preConfirm: function () { return readPolicyForm(false); }
            });
            if (!answer.isConfirmed) return;
            run('Saving...', '/Admin/Outreach/UpdatePolicy', {
                businessId: Number(row.dataset.businessId), policyId: Number(row.dataset.policyId),
                documentRefs: answer.value.refs, note: answer.value.note
            });
        },

        approvePolicy: async function (button) {
            var row = button.closest('tr');
            if (!(row.dataset.refs || '').trim()) {
                fire({ icon: 'warning', title: 'Document references missing', text: 'Edit the draft and add the references of the legitimate interests assessment, the legal opinion and the privacy notice first.', confirmButtonColor: BLUE });
                return;
            }
            var answer = await Swal['fire']({
                title: 'Approve the ' + escapeHtml(row.dataset.market) + ' policy (v' + escapeHtml(row.dataset.version) + ')?',
                html: '<div style="text-align:left;font-size:14px;line-height:1.9;">' +
                    '<label><input type="checkbox" id="oxGateOpinion"> The legal opinion is in place</label><br>' +
                    '<label><input type="checkbox" id="oxGateNotice"> The Business Prospecting Privacy Notice is published</label><br>' +
                    '<label><input type="checkbox" id="oxGateLia"> The legitimate interests assessment is complete</label></div>' +
                    '<div style="font-size:13px;color:#5E7385;margin-top:10px;">Real emails to this market become possible once the go-live checklist of a campaign is complete. An earlier approved version is superseded. ' +
                    'Not sure what the documents must say? Close this dialog and open "What the policy documents must cover".</div>',
                icon: 'warning', showCancelButton: true, confirmButtonText: 'Approve policy', cancelButtonText: 'Cancel', confirmButtonColor: BLUE,
                focusConfirm: false,
                preConfirm: function () {
                    var ids = ['oxGateOpinion', 'oxGateNotice', 'oxGateLia'];
                    for (var i = 0; i < ids.length; i++) {
                        if (!document.getElementById(ids[i]).checked) {
                            Swal.showValidationMessage('Confirm all three before approving.');
                            return false;
                        }
                    }
                    return true;
                }
            });
            if (!answer.isConfirmed) return;
            run('Approving...', '/Admin/Outreach/ApprovePolicy', {
                businessId: Number(row.dataset.businessId), policyId: Number(row.dataset.policyId),
                isLegalOpinionInPlace: true, isPrivacyNoticePublished: true, isInterestsAssessmentComplete: true
            });
        },

        suspendPolicy: async function (button) {
            var row = button.closest('tr');
            var answer = await fire({
                title: 'Suspend the ' + row.dataset.market + ' policy?',
                text: 'Real emails to this market stop from the next dispatcher cycle. Queued emails wait and are not cancelled. Dry runs keep working. Mail already submitted is not recalled.',
                icon: 'warning', showCancelButton: true, confirmButtonText: 'Yes, suspend', cancelButtonText: 'Cancel', confirmButtonColor: '#C24A4A'
            });
            if (!answer.isConfirmed) return;
            run('Suspending...', '/Admin/Outreach/SuspendPolicy', { businessId: Number(row.dataset.businessId), policyId: Number(row.dataset.policyId) });
        },

        retirePolicy: async function (button) {
            var row = button.closest('tr');
            var answer = await fire({
                title: 'Retire this policy version?',
                text: 'It becomes Superseded and can no longer be approved. It stays in the list for the record. To continue with this market, create a new policy.',
                icon: 'warning', showCancelButton: true, confirmButtonText: 'Retire', cancelButtonText: 'Cancel', confirmButtonColor: '#C24A4A'
            });
            if (!answer.isConfirmed) return;
            run('Retiring...', '/Admin/Outreach/SupersedePolicy', { businessId: Number(row.dataset.businessId), policyId: Number(row.dataset.policyId) });
        },

        // ---- live settings and platform pause (R36): the server validates the whole save again
        saveSettings: async function () {
            var values = {};
            document.querySelectorAll('#oxSettings [data-setting-key]').forEach(function (el) {
                values[el.getAttribute('data-setting-key')] = el.value;
            });

            BlockUI.show('Saving settings...');
            try {
                var result = await postJson('/Admin/Outreach/SaveSettings', { values: values });
                BlockUI.hide();
                if (result.success) {
                    fire({ icon: 'success', title: 'Done', text: result.message, confirmButtonColor: BLUE })
                        .then(function () { window.location.reload(); });
                } else if (result.errors && result.errors.length) {
                    Swal['fire']({
                        icon: 'error', title: 'Settings not saved', confirmButtonColor: BLUE,
                        html: '<div style="text-align:left;font-size:14px;">' + escapeHtml(result.message) +
                            '<ul style="margin:8px 0 0 18px;padding:0;">' +
                            result.errors.map(function (e) { return '<li>' + escapeHtml(e) + '</li>'; }).join('') + '</ul></div>'
                    });
                } else {
                    err(result.message);
                }
            } catch (e) {
                BlockUI.hide();
                err('An unexpected error occurred. Nothing was saved.');
            }
        },

        pauseSending: async function () {
            var answer = await Swal['fire']({
                title: 'Pause all outreach sending?',
                html: 'No email of any business is sent from the next dispatcher cycle.<br>Nothing is cancelled: approved and queued emails wait until you resume.',
                icon: 'warning', input: 'textarea', inputLabel: 'Reason (required, up to 500 characters)',
                inputAttributes: { maxlength: '500', 'aria-label': 'Reason for pausing' },
                showCancelButton: true, confirmButtonText: 'Pause all sending', cancelButtonText: 'Cancel', confirmButtonColor: '#C24A4A',
                inputValidator: function (value) {
                    var text = (value || '').trim();
                    if (!text) return 'Enter a reason.';
                    if (text.length > 500) return 'At most 500 characters.';
                    return null;
                }
            });
            if (!answer.isConfirmed) return;
            run('Pausing...', '/Admin/Outreach/PauseSending', { reason: answer.value.trim() });
        },

        resumeSending: async function () {
            var answer = await Swal['fire']({
                title: 'Resume outreach sending?',
                html: 'Sending resumes from the next dispatcher cycle.<br>Every other condition (send window, daily limit, approvals, policy) still applies.',
                icon: 'question', input: 'textarea', inputLabel: 'Reason (required, up to 500 characters)',
                inputAttributes: { maxlength: '500', 'aria-label': 'Reason for resuming' },
                showCancelButton: true, confirmButtonText: 'Resume sending', cancelButtonText: 'Cancel', confirmButtonColor: BLUE,
                inputValidator: function (value) {
                    var text = (value || '').trim();
                    if (!text) return 'Enter a reason.';
                    if (text.length > 500) return 'At most 500 characters.';
                    return null;
                }
            });
            if (!answer.isConfirmed) return;
            run('Resuming...', '/Admin/Outreach/ResumeSending', { reason: answer.value.trim() });
        },

        cannotApprove: function () {
            fire({
                icon: 'warning', title: 'Connection test needed',
                text: 'This account has no passed connection test with its current settings. The business runs Test connection on its Email senders page, then you can approve it.',
                confirmButtonColor: BLUE
            });
        }
    };
})();

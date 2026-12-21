/**
 * Cold email outreach: Phase B reporting (task 23.3, mockup tabs 6 and 16). Campaign notes on the
 * campaign Overview page, the Results card (attribution) on the prospect page, and the evaluation
 * group form. Every rule is checked again on the server; the messages it returns name each field.
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function escapeHtml(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    function value(id) {
        var el = document.getElementById(id);
        return el ? el.value : '';
    }

    function warn(title, text) {
        return Swal.fire({ title: title, html: escapeHtml(text).replace(/\n/g, '<br>'), icon: 'warning', confirmButtonColor: BLUE });
    }

    function failed(text) {
        return Swal.fire({ title: 'Error', html: escapeHtml(text).replace(/\n/g, '<br>'), icon: 'error', confirmButtonColor: BLUE });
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
            failed('An unexpected error occurred. Please try again.');
            return null;
        }
    }

    // ------------------------------------------------------------------ campaign notes

    window.oxAddCampaignNote = async function () {
        var section = document.getElementById('oxCampaignNotes');
        var text = value('oxNoteText').trim();
        if (!text) {
            warn('Write the note', 'The note needs 1 to 4,000 characters.');
            return;
        }
        if (text.length > 4000) {
            warn('The note is too long', 'The note is ' + text.length.toLocaleString() + ' characters; the most is 4,000.');
            return;
        }

        var data = await post('/Outreach/AxPostAddCampaignNote', {
            campaignId: parseInt(section.dataset.campaignId, 10),
            category: parseInt(value('oxNoteCategory'), 10),
            noteText: text
        }, 'Saving the note...');
        if (!data) return;

        if (data.success) {
            Swal.fire({ title: 'Note saved', text: data.message, icon: 'success', confirmButtonColor: BLUE })
                .then(function () {
                    // The newest note is on page 1.
                    if (window.location.search === '?notesPage=1') window.location.reload();
                    else window.location.assign(window.location.pathname + '?notesPage=1#oxCampaignNotes');
                });
        } else {
            warn('Note not saved', data.message);
        }
    };

    // ------------------------------------------------------------------ prospect attribution

    window.oxSaveAttribution = async function () {
        var section = document.getElementById('oxAttribution');
        var fields = [
            { id: 'oxAttrTrials', label: 'Trial registrations' },
            { id: 'oxAttrActivated', label: 'Activated trials' },
            { id: 'oxAttrPaid', label: 'Paid subscriptions' }
        ];
        var errors = [];
        fields.forEach(function (field) {
            var text = value(field.id).trim();
            if (text !== '' && !/^\d+$/.test(text)) {
                errors.push(field.label + ': "' + text + '" is not a whole number from 0. Leave it blank if you do not know.');
            }
        });
        if (value('oxAttrNote').trim().length > 1000) {
            errors.push('Note: the most is 1,000 characters.');
        }
        if (errors.length > 0) {
            warn('Nothing was saved', errors.join('\n'));
            return;
        }

        var data = await post('/Outreach/AxPostSaveProspectAttribution', {
            prospectId: parseInt(section.dataset.prospectId, 10),
            trialRegistrations: value('oxAttrTrials'),
            activatedTrials: value('oxAttrActivated'),
            paidSubscriptions: value('oxAttrPaid'),
            note: value('oxAttrNote')
        }, 'Saving the results...');
        if (!data) return;

        if (data.success) {
            Swal.fire({ title: 'Results saved', text: data.message, icon: 'success', confirmButtonColor: BLUE })
                .then(function () { window.location.reload(); });
        } else {
            warn('Results not saved', data.message);
        }
    };

    // ------------------------------------------------------------------ evaluation group form

    function membershipOf(row) {
        var checked = row.querySelector('input[type="radio"]:checked');
        return checked ? checked.value : 'notchosen';
    }

    window.oxGroupMembershipChanged = function (radio) {
        var row = radio.closest('tr');
        var note = row.querySelector('.ox-exclusion-note');
        var isExcluded = membershipOf(row) === 'excluded';
        note.disabled = !isExcluded;
        note.placeholder = isExcluded ? 'Why it is left out' : '—';
        if (isExcluded) note.focus();
    };

    window.oxSaveGroup = async function () {
        var form = document.getElementById('oxGroupForm');
        var groupId = form.dataset.groupId ? parseInt(form.dataset.groupId, 10) : null;
        var name = value('oxGroupName').trim();
        var market = value('oxGroupMarket');

        var errors = [];
        if (!name) errors.push('Name: enter a name (1 to 100 characters).');
        else if (name.length > 100) errors.push('Name: ' + name.length + ' characters; the most is 100.');
        if (!market) errors.push('Market: choose a market from the list.');
        if (value('oxGroupRegion').trim().length > 100) errors.push('Region label: the most is 100 characters.');

        var memberships = [];
        var added = 0, excluded = 0, removed = 0;
        form.querySelectorAll('tr.ox-group-candidate').forEach(function (row) {
            var membership = membershipOf(row);
            var note = row.querySelector('.ox-exclusion-note').value.trim();
            if (membership === 'excluded' && note.length > 500) {
                errors.push(row.dataset.campaignName + ': the reason is ' + note.length + ' characters; the most is 500.');
            }
            var initial = row.dataset.initial;
            if (membership !== initial) {
                if (membership === 'included') added++;
                else if (membership === 'excluded') excluded++;
                else removed++;
            }
            memberships.push({ campaignId: parseInt(row.dataset.campaignId, 10), membership: membership, exclusionNote: membership === 'excluded' ? note : null });
        });

        if (errors.length > 0) {
            warn('Nothing was saved', errors.join('\n'));
            return;
        }

        if (groupId !== null && added + excluded + removed > 0) {
            var parts = [];
            if (added) parts.push(added + (added === 1 ? ' campaign included' : ' campaigns included'));
            if (excluded) parts.push(excluded + (excluded === 1 ? ' campaign excluded' : ' campaigns excluded'));
            if (removed) parts.push(removed + (removed === 1 ? ' campaign removed' : ' campaigns removed'));
            var confirmed = await Swal.fire({
                title: 'Save the evaluation group?',
                html: escapeHtml(parts.join(', ')) + '.<br>Each change is logged and applies to the next report.<br>Campaign results do not change.',
                icon: 'question',
                showCancelButton: true,
                confirmButtonText: 'Save group',
                cancelButtonText: 'Cancel',
                confirmButtonColor: BLUE
            });
            if (!confirmed.isConfirmed) return;
        }

        var data = await post('/Outreach/AxPostSaveEvaluationGroup', {
            groupId: groupId,
            name: name,
            marketCode: market,
            regionLabel: value('oxGroupRegion'),
            memberships: memberships
        }, 'Saving the group...');
        if (!data) return;

        if (!data.success) {
            warn('Group not saved', data.message);
            return;
        }

        if (groupId === null) {
            // New group: continue straight to choosing its campaigns.
            Swal.fire({ title: 'Group created', text: 'Now choose which campaigns of market ' + market + ' are included. Only email campaigns that have this market set are listed.', icon: 'success', confirmButtonColor: BLUE })
                .then(function () { window.location.href = '/Outreach/EvaluationGroupEdit/' + data.groupId; });
            return;
        }
        if (market !== form.dataset.market) {
            // The market changed (allowed only while the group has no campaigns): list its campaigns.
            Swal.fire({ title: 'Saved', text: 'The market is now ' + market + '. Choose which of its campaigns are included.', icon: 'success', confirmButtonColor: BLUE })
                .then(function () { window.location.reload(); });
            return;
        }
        Swal.fire({ title: 'Saved', text: data.message, icon: 'success', confirmButtonColor: BLUE })
            .then(function () { window.location.href = '/Outreach/EvaluationGroup/' + groupId; });
    };
})();

/**
 * Prospects & Campaigns — CRUD, activities, convert-to-lead, and Excel import.
 * Follows the platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> Swal.
 */
(function () {
    'use strict';

    function token() {
        var el = document.querySelector('input[name="__RequestVerificationToken"]');
        return el ? el.value : '';
    }

    function jsonHeaders() {
        return { 'Content-Type': 'application/json', 'RequestVerificationToken': token() };
    }

    function esc(v) {
        if (v === null || v === undefined) return '';
        return String(v).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
    }

    function ok(title, text) {
        return Swal.fire({ icon: 'success', title: title, text: text, confirmButtonColor: '#0D5EA6' });
    }
    function err(text) {
        return Swal.fire({ icon: 'error', title: 'Error', text: text, confirmButtonColor: '#0D5EA6' });
    }
    function warn(text) {
        return Swal.fire({ icon: 'warning', title: 'Validation', text: text, confirmButtonColor: '#0D5EA6' });
    }

    async function postJson(url, payload) {
        var response = await fetch(url, { method: 'POST', headers: jsonHeaders(), body: JSON.stringify(payload) });
        return await response.json();
    }

    function val(id) { var el = document.getElementById(id); return el ? el.value : ''; }
    function num(id) { var v = val(id); return v === '' ? null : parseInt(v, 10); }
    function strOrNull(id) { var v = val(id); return v && v.trim() !== '' ? v.trim() : null; }

    // ══════════════════════════════════════════════════════════
    // CAMPAIGNS
    // ══════════════════════════════════════════════════════════

    window.openCreateCampaignModal = function () {
        document.getElementById('campaignModalTitle').textContent = 'New Campaign';
        document.getElementById('campaignId').value = '';
        ['campaignName', 'campaignMarket', 'campaignNotes'].forEach(function (id) { document.getElementById(id).value = ''; });
        setMarketOptionsVisible(null);
        // A new campaign is run by its creator unless another user is chosen.
        var newMarketer = document.getElementById('campaignMarketer');
        setMarketerOptions(newMarketer, '');
        newMarketer.value = newMarketer.dataset.defaultUserId || '';
        newMarketer.dataset.original = '';
        newMarketer.disabled = false;
        newMarketer.title = '';
        document.getElementById('campaignProduct').value = '';
        document.getElementById('campaignStart').value = '';
        document.getElementById('campaignEnd').value = '';
        document.getElementById('campaignTarget').value = '0';
        document.getElementById('campaignStatusField').style.display = 'none';
        document.getElementById('campaignModal').style.display = 'flex';
    };

    // A market that was switched off stays selectable only on a campaign that already uses it.
    function setMarketOptionsVisible(currentCode) {
        var select = document.getElementById('campaignMarket');
        Array.prototype.forEach.call(select.options, function (option) {
            if (option.dataset.inactive !== '1') return;
            var inUse = currentCode && option.value === currentCode;
            option.hidden = !inUse;
            option.disabled = !inUse;
        });
    }

    function escapeHtmlText(text) {
        var span = document.createElement('span');
        span.textContent = text || '';
        return span.innerHTML;
    }

    // Marketer list: a user who is no longer active is selectable only on a campaign they already run,
    // and "Not set" is offered only while the campaign has no marketer (a blank never clears one).
    function setMarketerOptions(select, currentUserId) {
        Array.prototype.forEach.call(select.options, function (option) {
            if (option.dataset.inactive === '1') {
                var inUse = currentUserId && option.value === currentUserId;
                option.hidden = !inUse;
                option.disabled = !inUse;
            } else if (option.value === '') {
                option.hidden = !!currentUserId;
            }
        });
    }

    function marketerName(select) {
        var option = select.selectedOptions && select.selectedOptions[0];
        return option && option.dataset.name ? option.dataset.name : 'nobody';
    }

    window.editCampaign = function (id, name, productId, market, start, end, target, status, ownerUserId, canChangeMarketer) {
        document.getElementById('campaignModalTitle').textContent = 'Edit Campaign';
        document.getElementById('campaignId').value = id;
        document.getElementById('campaignName').value = name || '';
        document.getElementById('campaignProduct').value = productId === null || productId === undefined ? '' : productId;
        setMarketOptionsVisible(market);
        document.getElementById('campaignMarket').value = market || '';
        var marketer = document.getElementById('campaignMarketer');
        setMarketerOptions(marketer, ownerUserId || '');
        marketer.value = ownerUserId || '';
        marketer.dataset.original = ownerUserId || '';
        marketer.dataset.originalName = marketerName(marketer);
        marketer.disabled = canChangeMarketer === false;
        marketer.title = marketer.disabled ? 'Only the current marketer, an owner of the business or a Super Admin can change this.' : '';
        document.getElementById('campaignStart').value = start || '';
        document.getElementById('campaignEnd').value = end || '';
        document.getElementById('campaignTarget').value = target != null ? target : 0;
        document.getElementById('campaignStatusField').style.display = 'block';
        document.getElementById('campaignStatus').value = status;
        document.getElementById('campaignModal').style.display = 'flex';
    };

    window.closeCampaignModal = function () {
        document.getElementById('campaignModal').style.display = 'none';
    };

    window.submitCampaign = async function () {
        var id = val('campaignId');
        var payload = {
            name: val('campaignName'),
            salesProductId: num('campaignProduct'),
            marketCode: strOrNull('campaignMarket'),
            startDate: strOrNull('campaignStart'),
            endDate: strOrNull('campaignEnd'),
            weeklyCallTarget: parseInt(val('campaignTarget') || '0', 10),
            notes: strOrNull('campaignNotes'),
            ownerUserId: strOrNull('campaignMarketer')
        };
        if (!payload.name) { warn('Campaign name is required.'); return; }

        // Changing the marketer of an existing campaign needs two confirmations (the server checks the flag).
        var marketerSelect = document.getElementById('campaignMarketer');
        if (id && payload.ownerUserId && payload.ownerUserId !== (marketerSelect.dataset.original || '')) {
            var fromName = marketerSelect.dataset.original ? marketerSelect.dataset.originalName : 'nobody';
            var toName = marketerName(marketerSelect);
            var first = await Swal.fire({
                title: 'Change the marketer?',
                html: 'This campaign is run by <b>' + escapeHtmlText(fromName) + '</b>. It will move to <b>' + escapeHtmlText(toName) + '</b>.',
                icon: 'question', showCancelButton: true, confirmButtonText: 'Continue', cancelButtonText: 'Cancel', confirmButtonColor: '#0D5EA6'
            });
            if (!first.isConfirmed) return;
            var second = await Swal.fire({
                title: 'Please confirm again',
                html: 'Marketer: <b>' + escapeHtmlText(fromName) + '</b> &rarr; <b>' + escapeHtmlText(toName) + '</b>.<br>The change is recorded in the audit trail with your name and the time.',
                icon: 'warning', showCancelButton: true, confirmButtonText: 'Yes, change the marketer', cancelButtonText: 'Cancel', confirmButtonColor: '#C24A4A'
            });
            if (!second.isConfirmed) return;
            payload.isMarketerChangeConfirmed = true;
        }

        var url = '/Prospecting/AxPostCreateCampaign';
        if (id) {
            url = '/Prospecting/AxPostUpdateCampaign';
            payload.id = parseInt(id, 10);
            payload.status = parseInt(val('campaignStatus') || '2', 10);
        }

        BlockUI.show('Saving...');
        try {
            var result = await postJson(url, payload);
            BlockUI.hide();
            if (result.success) {
                closeCampaignModal();
                ok('Saved', 'Campaign saved.').then(function () { window.location.reload(); });
            } else { err(result.message); }
        } catch (e) { BlockUI.hide(); err('An unexpected error occurred.'); }
    };

    // ══════════════════════════════════════════════════════════
    // PROSPECTS — working list (AJAX-loaded table)
    // ══════════════════════════════════════════════════════════

    var listCampaignId = 0;
    var currentPage = 1;

    window.initProspectsList = function (campaignId) {
        listCampaignId = campaignId;
        loadProspects(1);
    };

    window.applyProspectFilters = function () { loadProspects(1); };
    window.clearProspectFilters = function () {
        document.getElementById('filterPriority').value = '';
        document.getElementById('filterStatus').value = '';
        document.getElementById('filterSegment').value = '';
        document.getElementById('filterNextAction').value = '';
        loadProspects(1);
    };

    function priorityPill(p) {
        if (p === 'A') return 'pill-green';
        if (p === 'B') return 'pill-gold';
        return 'pill-grey';
    }
    function statusPill(s) {
        switch (s) {
            case 3: return 'pill-blue';
            case 4: return 'pill-cyan';
            case 5: return 'pill-green';
            case 6: return 'pill-grey';
            default: return 'pill-slate';
        }
    }
    var STATUS_NAMES = { 1: 'Research', 2: 'Ready', 3: 'Contacting', 4: 'Engaged', 5: 'Converted', 6: 'Disqualified' };
    var ACTIVITY_NAMES = { 1: 'Research', 2: 'Call', 3: 'Email', 4: 'Meeting', 5: 'Demo', 6: 'Note', 7: 'Social', 8: 'Other' };

    async function loadProspects(page) {
        currentPage = page || 1;
        var params = new URLSearchParams();
        params.set('campaignId', listCampaignId);
        params.set('page', currentPage);
        params.set('pageSize', 15);
        var pr = val('filterPriority'); if (pr) params.set('priority', pr);
        var st = val('filterStatus'); if (st) params.set('status', st);
        var sg = val('filterSegment'); if (sg) params.set('segment', sg);
        var na = val('filterNextAction'); if (na) params.set('nextAction', na);

        var body = document.getElementById('prospectTableBody');
        BlockUI.show('Loading...');
        try {
            var response = await fetch('/Prospecting/AxGetProspects?' + params.toString());
            var result = await response.json();
            BlockUI.hide();

            if (!result.success) { err(result.message); return; }
            renderProspects(result.data, result.pagination);
        } catch (e) {
            BlockUI.hide();
            body.innerHTML = '<tr><td colspan="8" style="text-align:center;color:#C24A4A;padding:24px;">Failed to load prospects.</td></tr>';
        }
    }

    function fmtDate(iso) {
        if (!iso) return '';
        var d = new Date(iso);
        if (isNaN(d)) return '';
        return d.toLocaleDateString(undefined, { day: '2-digit', month: 'short' });
    }

    // Formats a TimeOnly value (serialized as "HH:mm" or "HH:mm:ss") to "HH:mm". Returns '' if empty.
    function fmtTime(t) {
        if (!t) return '';
        var s = String(t);
        var m = s.match(/^(\d{1,2}):(\d{2})/);
        if (!m) return '';
        return m[1].padStart(2, '0') + ':' + m[2];
    }

    // Privacy-safe "contact / phone on file" badges for the Next Action column, shared by the
    // working list and the activity view so they look identical. Rendered as small rounded chips so
    // they read as deliberate badges, not faint marks. We never show the actual name/number — only
    // that one is on file (generic tooltip); the real values live on the prospect detail.
    // Interaction-signal pill for the most recent activity, matching the activity-view convention
    // (positive → green, neutral → blue, negative → red). Shown in the working-list Last Activity
    // column so the tone of the last contact is visible without opening the prospect.
    function signalPill(sentiment) {
        var label = sentiment === 1 ? 'Positive' : (sentiment === 2 ? 'Neutral' : (sentiment === 3 ? 'Negative' : ''));
        if (!label) return '';
        var cls = sentiment === 1 ? 'pill-green' : (sentiment === 2 ? 'pill-blue' : 'pill-red');
        return '<div style="margin-top:4px;"><span class="pill pill-sm ' + cls + '">' + label + '</span></div>';
    }

    function nextActionBadges(hasContact, hasPhone, hasEmail) {
        if (!hasContact && !hasPhone && !hasEmail) return '';
        // Soft rounded chips, aligned on their own baseline, with light elegant tints:
        //   user/contact → blue, phone → green, email → amber. Only presence is shown, never the value.
        var base = 'display:inline-flex;align-items:center;justify-content:center;width:22px;height:22px;border-radius:7px;margin-left:6px;';
        var blue = base + 'background:rgba(13,94,166,.08);color:#0D5EA6;';
        var green = base + 'background:rgba(18,152,103,.10);color:#129867;';
        var amber = base + 'background:rgba(200,145,46,.10);color:#C8912E;';
        var userSvg = '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2"/><circle cx="12" cy="7" r="4"/></svg>';
        var phoneSvg = '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M22 16.92v3a2 2 0 0 1-2.18 2 19.79 19.79 0 0 1-8.63-3.07 19.5 19.5 0 0 1-6-6 19.79 19.79 0 0 1-3.07-8.67A2 2 0 0 1 4.11 2h3a2 2 0 0 1 2 1.72c.13.96.36 1.9.7 2.81a2 2 0 0 1-.45 2.11L8.09 9.91a16 16 0 0 0 6 6l1.27-1.27a2 2 0 0 1 2.11-.45c.91.34 1.85.57 2.81.7A2 2 0 0 1 22 16.92z"/></svg>';
        var mailSvg = '<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="2" y="4" width="20" height="16" rx="2"/><path d="m22 7-10 6L2 7"/></svg>';
        // Wrapper keeps the badges on one line, vertically centred against the text.
        var out = '<span style="display:inline-flex;align-items:center;vertical-align:middle;">';
        if (hasContact) {
            out += '<span title="Contact name on file" aria-label="Contact name on file" style="' + blue + '">' + userSvg + '</span>';
        }
        if (hasPhone) {
            out += '<span title="Phone number on file" aria-label="Phone number on file" style="' + green + '">' + phoneSvg + '</span>';
        }
        if (hasEmail) {
            out += '<span title="Email address on file" aria-label="Email address on file" style="' + amber + '">' + mailSvg + '</span>';
        }
        out += '</span>';
        return out;
    }

    function renderProspects(items, pagination) {
        var body = document.getElementById('prospectTableBody');
        if (!items || items.length === 0) {
            body.innerHTML = '<tr><td colspan="8" style="text-align:center;color:#73889a;padding:24px;">No prospects match these filters.</td></tr>';
        } else {
            var html = '';
            items.forEach(function (p) {
                var last = p.lastActivityAtUtc
                    ? fmtDate(p.lastActivityAtUtc) + ' · ' + (p.lastActivityTypeName || ACTIVITY_NAMES[p.lastActivityType] || '')
                    : '—';
                var isStopPoint = (p.lastActivitySentiment === 3);

                // Interaction signal on the last activity: positive (green), neutral (blue) or
                // negative (red). Rendered as a small labelled pill beneath the date/type so the
                // operator can read the tone of the most recent contact at a glance.
                var lastCell = '<span style="color:' + (p.lastActivityAtUtc ? 'inherit' : '#73889a') + ';">' + esc(last) + '</span>';
                if (p.lastActivityAtUtc && p.lastActivitySentiment) {
                    lastCell += signalPill(p.lastActivitySentiment);
                }

                // Date + optional time prefix for the next action (e.g. "20 Oct 10:00 — ").
                var whenPrefix = '';
                if (p.nextActionDate) {
                    whenPrefix = fmtDate(p.nextActionDate) + (p.nextActionTime ? ' ' + fmtTime(p.nextActionTime) : '') + ' — ';
                }

                // Privacy: a contact name / phone attached to the follow-up is shown ONLY as a badge —
                // never the actual value (the server sends presence flags, not the data).
                var contactIcons = nextActionBadges(p.hasNextActionContact, p.hasNextActionPhone, p.hasNextActionEmail);

                var next = p.nextAction
                    ? '<span style="color:#C8912E;font-weight:700;">' + whenPrefix + esc(p.nextAction) + '</span>' + contactIcons
                    : (whenPrefix || contactIcons
                        ? '<span style="color:#C8912E;font-weight:700;">' + whenPrefix + 'Follow up</span>' + contactIcons
                        : '<span style="color:#73889a;">—</span>');
                // When the prospect is at a stop point, note it right in the Next Action column so the
                // reason there is no next step is explained where the user looks for one.
                if (isStopPoint) {
                    next += '<div style="font-size:11px;font-weight:700;color:#C24A4A;margin-top:3px;">Stopped — last contact was negative</div>';
                }
                var action = (p.status === 4)
                    ? '<button class="tbl-action tbl-action--primary" onclick="location.href=\'/Prospecting/ProspectDetail/' + p.id + '\'">Convert</button>'
                    : '';
                // Exclude = Disqualified (6): never contacted again, unsent emails cancelled. Restore puts it back in Research.
                prospectNames[p.id] = p.name;
                if (p.status >= 1 && p.status <= 4) {
                    action += '<button class="tbl-action tbl-action--secondary" title="Exclude this prospect from the campaign" onclick="excludeProspect(' + p.id + ')">Exclude</button>';
                } else if (p.status === 6) {
                    action += '<button class="tbl-action tbl-action--secondary" title="Put this prospect back in Research" onclick="restoreProspect(' + p.id + ')">Restore</button>';
                }
                // Stop point: the most recent activity had a negative interaction signal (sentiment 3).
                // Surfaced so the operator can see at a glance which prospects hit a dead end
                // (e.g. "not a fit", "do not contact", closed business) without opening each one.
                var stopPoint = isStopPoint
                    ? '<div style="display:inline-flex;align-items:center;gap:4px;font-size:11px;font-weight:700;color:#C24A4A;margin-top:3px;"><svg width="11" height="11" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2"><circle cx="12" cy="12" r="10"/><line x1="15" y1="9" x2="9" y2="15"/><line x1="9" y1="9" x2="15" y2="15"/></svg>Stop point</div>'
                    : '';
                html += '<tr>' +
                    '<td><a href="/Prospecting/ProspectDetail/' + p.id + '" style="color:var(--blue);font-weight:600;">' + esc(p.name) + '</a>' +
                    (p.location ? '<div style="font-size:11px;color:#73889a;">' + esc(p.location) + '</div>' : '') +
                    stopPoint + '</td>' +
                    '<td>' + esc(p.segment || '—') + '</td>' +
                    '<td><span class="pill pill-sm ' + priorityPill(p.priority) + '">' + esc(p.priority) + '</span></td>' +
                    '<td style="font-weight:700;">' + p.total + '</td>' +
                    '<td><span class="pill pill-sm ' + statusPill(p.status) + '">' + (STATUS_NAMES[p.status] || '') + '</span></td>' +
                    '<td>' + lastCell + '</td>' +
                    '<td>' + next + '</td>' +
                    '<td style="white-space:nowrap;text-align:right;">' +
                    // The buttons sit in a flex row so they keep an even gap between them.
                    '<div style="display:inline-flex;gap:8px;align-items:center;">' +
                    '<a href="/Prospecting/ProspectDetail/' + p.id + '" target="_blank" rel="noopener" class="tbl-action tbl-action--secondary">Open</a>' + action + '</div></td>' +
                    '</tr>';
            });
            body.innerHTML = html;
        }
        renderPagination(pagination);
    }

    function renderPagination(p) {
        var info = document.getElementById('prospectPaginationInfo');
        var controls = document.getElementById('prospectPaginationControls');
        if (!p || p.totalCount === 0) { info.textContent = ''; controls.innerHTML = ''; return; }
        var from = (p.currentPage - 1) * p.pageSize + 1;
        var to = Math.min(p.currentPage * p.pageSize, p.totalCount);
        info.textContent = 'Showing ' + from + '–' + to + ' of ' + p.totalCount;
        var html = '';
        if (p.currentPage > 1) html += '<button class="btn btn-secondary" style="padding:6px 12px;font-size:13px;" onclick="gotoProspectPage(' + (p.currentPage - 1) + ')">Previous</button> ';
        if (p.currentPage < p.totalPages) html += '<button class="btn btn-secondary" style="padding:6px 12px;font-size:13px;" onclick="gotoProspectPage(' + (p.currentPage + 1) + ')">Next</button>';
        controls.innerHTML = html;
    }
    window.gotoProspectPage = function (page) { loadProspects(page); };

    // ── Exclude / restore from the worklist ──
    var prospectNames = {};

    async function setWorklistStatus(prospectId, status) {
        BlockUI.show('Updating...');
        try {
            var response = await fetch('/Prospecting/AxPostUpdateProspectStatus?prospectId=' + prospectId + '&status=' + status, {
                method: 'POST', headers: { 'RequestVerificationToken': token() }
            });
            var data = await response.json();
            BlockUI.hide();
            if (data.success) {
                ok('Done', data.message || 'Status updated.').then(function () { loadProspects(currentPage); });
            } else {
                err(data.message);
            }
        } catch (e) {
            BlockUI.hide();
            err('An unexpected error occurred.');
        }
    }

    window.excludeProspect = function (prospectId) {
        var name = prospectNames[prospectId] || 'this prospect';
        Swal.fire({
            title: 'Exclude prospect?',
            html: 'Exclude <b>' + esc(name) + '</b> from this campaign?<br>It is marked Disqualified and is never contacted again.<br>Any email not yet sent is cancelled; you can restore the prospect, but cancelled emails stay cancelled.',
            icon: 'warning',
            showCancelButton: true,
            confirmButtonText: 'Exclude',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#C24A4A'
        }).then(function (answer) {
            if (answer.isConfirmed) setWorklistStatus(prospectId, 6);
        });
    };

    window.restoreProspect = function (prospectId) {
        var name = prospectNames[prospectId] || 'this prospect';
        Swal.fire({
            title: 'Restore prospect?',
            html: 'Put <b>' + esc(name) + '</b> back in Research?',
            icon: 'question',
            showCancelButton: true,
            confirmButtonText: 'Restore',
            cancelButtonText: 'Cancel',
            confirmButtonColor: '#0D5EA6'
        }).then(function (answer) {
            if (answer.isConfirmed) setWorklistStatus(prospectId, 1);
        });
    };

    // ── Add / Edit prospect ──
    window.openCreateProspectModal = function () {
        document.getElementById('prospectModalTitle').textContent = 'Add Prospect';
        document.getElementById('prospectId').value = '';
        ['prospectName', 'prospectSegment', 'prospectLocation', 'prospectBusinessType', 'prospectContactRole',
            'prospectPhone', 'prospectEmail', 'prospectWebsite', 'prospectWhyFit', 'prospectEvidence',
            'prospectSourceUrl', 'prospectFirstContact', 'prospectNextAction', 'prospectNextActionDate'].forEach(function (id) {
                var el = document.getElementById(id); if (el) el.value = '';
            });
        ['prospectIcp', 'prospectPain', 'prospectAccess', 'prospectLearning'].forEach(function (id) { document.getElementById(id).value = '0'; });
        document.getElementById('prospectModal').style.display = 'flex';
    };

    window.closeProspectModal = function () { document.getElementById('prospectModal').style.display = 'none'; };

    function scoreOk(id) { var v = parseInt(val(id) || '0', 10); return v >= 0 && v <= 5; }

    window.submitProspect = async function () {
        var name = val('prospectName');
        if (!name) { warn('Prospect name is required.'); return; }
        if (!scoreOk('prospectIcp') || !scoreOk('prospectPain') || !scoreOk('prospectAccess') || !scoreOk('prospectLearning')) {
            warn('Each score must be between 0 and 5.'); return;
        }
        var campaignId = parseInt(document.getElementById('campaignIdField').value, 10);
        var id = val('prospectId');
        var payload = {
            prospectCampaignId: campaignId,
            name: name,
            segment: strOrNull('prospectSegment'),
            location: strOrNull('prospectLocation'),
            businessType: strOrNull('prospectBusinessType'),
            publicContactRole: strOrNull('prospectContactRole'),
            phone: strOrNull('prospectPhone'),
            email: strOrNull('prospectEmail'),
            website: strOrNull('prospectWebsite'),
            whyFit: strOrNull('prospectWhyFit'),
            publicEvidence: strOrNull('prospectEvidence'),
            researchSourceUrl: strOrNull('prospectSourceUrl'),
            recommendedFirstContact: strOrNull('prospectFirstContact'),
            icpFitScore: parseInt(val('prospectIcp') || '0', 10),
            painProbabilityScore: parseInt(val('prospectPain') || '0', 10),
            accessibilityScore: parseInt(val('prospectAccess') || '0', 10),
            learningValueScore: parseInt(val('prospectLearning') || '0', 10),
            nextAction: strOrNull('prospectNextAction'),
            nextActionDate: strOrNull('prospectNextActionDate')
        };
        var url = '/Prospecting/AxPostCreateProspect';
        if (id) { url = '/Prospecting/AxPostUpdateProspect'; payload.id = parseInt(id, 10); }

        BlockUI.show('Saving...');
        try {
            var result = await postJson(url, payload);
            BlockUI.hide();
            if (result.success) {
                closeProspectModal();
                ok('Saved', 'Prospect saved.').then(function () { loadProspects(currentPage); });
            } else { err(result.message); }
        } catch (e) { BlockUI.hide(); err('An unexpected error occurred.'); }
    };

    // ══════════════════════════════════════════════════════════
    // PROSPECT DETAIL — status, activity, convert
    // ══════════════════════════════════════════════════════════

    window.changeProspectStatus = function (prospectId, status) {
        BlockUI.show('Updating...');
        fetch('/Prospecting/AxPostUpdateProspectStatus?prospectId=' + prospectId + '&status=' + status, {
            method: 'POST', headers: { 'RequestVerificationToken': token() }
        }).then(function (r) { return r.json(); }).then(function (data) {
            BlockUI.hide();
            if (data.success) { ok('Done', data.message || 'Status updated.').then(function () { window.location.reload(); }); }
            else { err(data.message); window.location.reload(); }
        }).catch(function () { BlockUI.hide(); err('An unexpected error occurred.'); });
    };

    function setEl(id, v) { var el = document.getElementById(id); if (el) el.value = (v === null || v === undefined) ? '' : v; }
    function showEl(id, show) { var el = document.getElementById(id); if (el) el.style.display = show ? '' : 'none'; }

    // Type-aware outcome presets (chips populate the Outcome field).
    var ACTIVITY_PRESETS = {
        // Research: fit assessment + "business looks dead" stop-points discovered while researching.
        '1': ['Strong ICP', 'Weak fit', 'Needs more research', 'Website down', 'Appears closed', 'No contact details found'],
        // Call: the full real-world spread — reached/not reached, gatekeepers, wrong-person,
        // dead-line / closed-business stop-points, and the common dispositions.
        '2': [
            'No answer', 'Left voicemail', 'Line disconnected', 'Wrong number',
            'Gatekeeper', 'Reached reception — not decision-maker', 'Decision-maker unavailable', 'Call back later',
            'Appears closed / out of business',
            'Spoke — interested', 'Spoke — not now', 'Spoke — not a fit', 'Do not contact'
        ],
        // Email: delivery + response dispositions, including hard bounces that flag a dead address.
        '3': ['Intro sent', 'Replied — interested', 'Replied — not now', 'No reply yet', 'Bounced', 'Auto-reply / away', 'Unsubscribed'],
        '4': ['Meeting booked', 'Met — positive', 'Met — no fit', 'No-show'],
        '5': ['Demo booked', 'Demo done — interested', 'Demo done — not now', 'No-show'],
        '6': [],
        '7': ['DM sent', 'Connected', 'Followed', 'No response'],
        '8': ['Appears closed / out of business', 'Do not contact']
    };

    function renderActivityPresets(type) {
        var box = document.getElementById('activityPresets');
        if (!box) return;
        box.innerHTML = '';
        (ACTIVITY_PRESETS[type] || []).forEach(function (p) {
            var b = document.createElement('button');
            b.type = 'button';
            b.className = 'act-chip';
            b.textContent = p;
            b.onclick = function () { setEl('activityOutcome', p); };
            box.appendChild(b);
        });
    }

    window.setActivityWhen = function (which) {
        var d = new Date();
        if (which === 'yesterday') d.setDate(d.getDate() - 1);
        if (which === 'today') d.setHours(9, 0, 0, 0);
        var pad = function (n) { return String(n).padStart(2, '0'); };
        setEl('activityOccurredAt', d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + 'T' + pad(d.getHours()) + ':' + pad(d.getMinutes()));
    };

    // Next-action shortcut chips (fill the text field).
    window.setNextAction = function (text) { setEl('activityNextAction', text); };

    // Next-action time shortcut chips (fill the time field with HH:mm).
    window.setNextActionTime = function (time) { setEl('activityNextActionTime', time); };

    // Due-date shortcut chips (set the date input relative to today).
    window.setNextActionDate = function (which) {
        var d = new Date();
        switch (which) {
            case 'tomorrow': d.setDate(d.getDate() + 1); break;
            case '3d': d.setDate(d.getDate() + 3); break;
            case 'nextweek': d.setDate(d.getDate() + 7); break;
            case '2w': d.setDate(d.getDate() + 14); break;
            case '1m': d.setMonth(d.getMonth() + 1); break;
        }
        var pad = function (n) { return String(n).padStart(2, '0'); };
        setEl('activityNextActionDate', d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()));
    };

    var activitySentiment = null; // null | 1 | 2 | 3
    window.pickActivitySentiment = function (btn) {
        var v = btn.getAttribute('data-v');
        // Toggle off if the same one is clicked again.
        if (activitySentiment === v) { activitySentiment = null; clearSentimentButtons(); return; }
        activitySentiment = v;
        clearSentimentButtons();
        btn.className = v === '1' ? 'on-pos' : (v === '2' ? 'on-neu' : 'on-neg');
    };
    function clearSentimentButtons() {
        var seg = document.getElementById('activitySentiment');
        if (!seg) return;
        seg.querySelectorAll('button').forEach(function (b) { b.className = ''; });
    }
    function setSentiment(v) {
        activitySentiment = (v === null || v === undefined || v === '') ? null : String(v);
        clearSentimentButtons();
        if (activitySentiment) {
            var seg = document.getElementById('activitySentiment');
            var btn = seg ? seg.querySelector('button[data-v="' + activitySentiment + '"]') : null;
            if (btn) btn.className = activitySentiment === '1' ? 'on-pos' : (activitySentiment === '2' ? 'on-neu' : 'on-neg');
        }
    }

    window.toggleActivityFollowUp = function (cb) {
        showEl('activityFollowUpBox', cb.checked);
    };
    function setFollowUp(on) {
        var cb = document.getElementById('activityIsFollowUp');
        if (cb) { cb.checked = !!on; showEl('activityFollowUpBox', !!on); }
    }

    window.openActivityModal = function () {
        // Add mode
        setEl('activityId', '');
        document.getElementById('activityModalTitle').textContent = 'Add Activity';
        setEl('activityType', '2'); // default Call — the most common logged action
        setEl('activityNewStatus', '');
        setEl('activityOccurredAt', '');
        setEl('activityOutcome', '');
        setEl('activityNotes', '');
        setEl('activityNextAction', '');
        setEl('activityNextActionDate', '');
        setEl('activityNextActionTime', '');
        setEl('activityNextActionContactName', '');
        setEl('activityNextActionPhone', '');
        setEl('activityNextActionEmail', '');
        setSentiment(null);
        setFollowUp(false);
        renderActivityPresets('2');
        setActivityWhen('now');
        showEl('activityNewStatusField', true); // status advance only relevant when adding
        document.getElementById('activityModal').style.display = 'flex';
    };

    window.editActivityFromRow = function (btn) {
        var row = btn.closest('.activity-row');
        if (!row) return;
        setEl('activityId', row.getAttribute('data-id'));
        document.getElementById('activityModalTitle').textContent = 'Edit Activity';
        var type = row.getAttribute('data-type');
        setEl('activityType', type);
        renderActivityPresets(type);
        setEl('activityOccurredAt', row.getAttribute('data-occurred'));   // "yyyy-MM-ddTHH:mm"
        setEl('activityOutcome', row.getAttribute('data-outcome'));
        setEl('activityNotes', row.getAttribute('data-notes'));
        setEl('activityNextAction', row.getAttribute('data-nextaction'));
        setEl('activityNextActionDate', row.getAttribute('data-nextactiondate'));
        setEl('activityNextActionTime', row.getAttribute('data-nextactiontime'));
        setEl('activityNextActionContactName', row.getAttribute('data-nextactioncontactname'));
        setEl('activityNextActionPhone', row.getAttribute('data-nextactionphone'));
        setEl('activityNextActionEmail', row.getAttribute('data-nextactionemail'));
        setSentiment(row.getAttribute('data-sentiment'));
        setFollowUp(row.getAttribute('data-isfollowup') === '1');
        showEl('activityNewStatusField', false); // editing a past entry shouldn't move the prospect's status
        document.getElementById('activityModal').style.display = 'flex';
    };

    window.closeActivityModal = function () { document.getElementById('activityModal').style.display = 'none'; };

    window.submitActivity = async function () {
        var editingId = val('activityId');
        var occurred = strOrNull('activityOccurredAt'); // datetime-local -> "yyyy-MM-ddTHH:mm" or null
        var isFollowUp = !!(document.getElementById('activityIsFollowUp') && document.getElementById('activityIsFollowUp').checked);
        var sentiment = activitySentiment ? parseInt(activitySentiment, 10) : null;

        if (editingId) {
            var updatePayload = {
                id: parseInt(editingId, 10),
                activityType: parseInt(val('activityType'), 10),
                occurredAtUtc: occurred,
                sentiment: sentiment,
                isFollowUp: isFollowUp,
                outcome: strOrNull('activityOutcome'),
                notes: strOrNull('activityNotes'),
                nextAction: strOrNull('activityNextAction'),
                nextActionDate: strOrNull('activityNextActionDate'),
                nextActionTime: strOrNull('activityNextActionTime'),
                nextActionContactName: strOrNull('activityNextActionContactName'),
                nextActionPhone: strOrNull('activityNextActionPhone'),
                nextActionEmail: strOrNull('activityNextActionEmail')
            };
            BlockUI.show('Saving...');
            try {
                var upd = await postJson('/Prospecting/AxPostUpdateActivity', updatePayload);
                BlockUI.hide();
                if (upd.success) {
                    closeActivityModal();
                    ok('Saved', 'Activity updated.').then(function () { window.location.reload(); });
                } else { err(upd.message); }
            } catch (e) { BlockUI.hide(); err('An unexpected error occurred.'); }
            return;
        }

        var payload = {
            prospectId: parseInt(val('activityProspectId'), 10),
            activityType: parseInt(val('activityType'), 10),
            occurredAtUtc: occurred,
            sentiment: sentiment,
            isFollowUp: isFollowUp,
            outcome: strOrNull('activityOutcome'),
            notes: strOrNull('activityNotes'),
            nextAction: strOrNull('activityNextAction'),
            nextActionDate: strOrNull('activityNextActionDate'),
            nextActionTime: strOrNull('activityNextActionTime'),
            nextActionContactName: strOrNull('activityNextActionContactName'),
            nextActionPhone: strOrNull('activityNextActionPhone'),
            nextActionEmail: strOrNull('activityNextActionEmail'),
            newStatus: num('activityNewStatus')
        };
        BlockUI.show('Saving...');
        try {
            var result = await postJson('/Prospecting/AxPostAddActivity', payload);
            BlockUI.hide();
            if (result.success) {
                closeActivityModal();
                ok('Recorded', 'Activity added.').then(function () { window.location.reload(); });
            } else { err(result.message); }
        } catch (e) { BlockUI.hide(); err('An unexpected error occurred.'); }
    };

    // Re-render outcome presets whenever the type changes.
    document.addEventListener('DOMContentLoaded', function () {
        var typeSel = document.getElementById('activityType');
        if (typeSel) typeSel.addEventListener('change', function () { renderActivityPresets(this.value); });
    });

    window.openConvertModal = function () { document.getElementById('convertModal').style.display = 'flex'; };
    window.closeConvertModal = function () { document.getElementById('convertModal').style.display = 'none'; };

    window.submitConvert = async function () {
        var firstName = val('convertFirstName');
        if (!firstName) { warn('A first name is required to create the contact.'); return; }
        var email = strOrNull('convertEmail');
        var phone = strOrNull('convertPhone');
        if (!email && !phone) { warn('Either an email or a phone number is required.'); return; }

        var payload = {
            prospectId: parseInt(val('convertProspectId'), 10),
            firstName: firstName,
            lastName: strOrNull('convertLastName'),
            email: email,
            phoneNumber: phone,
            companyName: strOrNull('convertCompany'),
            jobTitle: strOrNull('convertJobTitle'),
            country: strOrNull('convertCountry'),
            requestText: strOrNull('convertRequestText')
        };

        BlockUI.show('Converting...');
        try {
            var result = await postJson('/Prospecting/AxPostConvertToLead', payload);
            BlockUI.hide();
            if (result.success) {
                closeConvertModal();
                Swal.fire({
                    icon: 'success', title: 'Converted',
                    text: 'Contact and lead created. This prospect is now marked Converted.',
                    confirmButtonColor: '#0D5EA6'
                }).then(function () { window.location.reload(); });
            } else { err(result.message); }
        } catch (e) { BlockUI.hide(); err('Conversion failed. No contact or lead was created.'); }
    };

    // ══════════════════════════════════════════════════════════
    // IMPORT — preview + confirm
    // ══════════════════════════════════════════════════════════

    // ── Ask AI for prospects: generates a copy-ready prompt that teaches the AI the exact format ──
    window.openAiModal = function () {
        var modal = document.getElementById('aiModal');
        if (!modal) return;
        onAiChannelChanged();
        modal.style.display = 'flex';
    };

    // Research fields that an Email campaign always needs (R9.2). They are locked on for email.
    var AI_EMAIL_MANDATORY = ['email', 'website', 'evidence', 'source', 'legal'];
    // The market names come from the options of the list (the [outreach].[Market] table).
    function aiMarketName() {
        var select = document.getElementById('aiMarket');
        var option = select && select.selectedOptions && select.selectedOptions[0];
        return option && option.dataset.name ? option.dataset.name : '';
    }

    function aiFieldBoxes() {
        return Array.prototype.slice.call(document.querySelectorAll('#aiFields input[data-ai-field]'));
    }

    function aiFieldOn(name) {
        var box = document.querySelector('#aiFields input[data-ai-field="' + name + '"]');
        return !!(box && box.checked);
    }

    window.onAiChannelChanged = function () {
        var isEmail = val('aiChannel') !== 'call';
        aiFieldBoxes().forEach(function (box) {
            var mandatory = isEmail && AI_EMAIL_MANDATORY.indexOf(box.getAttribute('data-ai-field')) >= 0;
            if (mandatory) box.checked = true;
            box.disabled = mandatory;
        });
        var hint = document.getElementById('aiFieldsHint');
        if (hint) {
            hint.textContent = isEmail
                ? 'For email outreach, business email, website, evidence, source and legal status are required. Contact / role and phone are optional.'
                : 'Choose which research fields the AI should fill in.';
        }
        generateAiPrompt();
    };

    // Returns null when a prompt can be generated, otherwise the reason it cannot (R9.10).
    function aiPromptBlocker() {
        var market = val('aiMarket');
        if (!market) return 'Please select a market before generating the prompt.';
        if (market === 'OTHER' && val('aiChannel') !== 'call')
            return 'Email outreach is only available for the markets in the list. Choose one of them or switch to cold calls.';
        return null;
    }
    window.closeAiModal = function () {
        var modal = document.getElementById('aiModal');
        if (modal) modal.style.display = 'none';
    };

    // Builds the research prompt. The Portal never calls an AI service; it only produces text for
    // the Operator to copy (R9.8). Column names match the import template headers exactly.
    window.generateAiPrompt = function () {
        var out = document.getElementById('aiPromptOut');
        var blocker = aiPromptBlocker();
        if (blocker) {
            if (out) out.textContent = blocker;
            return;
        }

        var isEmail = val('aiChannel') !== 'call';
        var market = val('aiMarket');
        var marketName = aiMarketName();
        var industry = (val('aiIndustry') || '[your product]').trim();
        var region = (val('aiRegion') || '').trim();
        var desc = (val('aiDesc') || '[who you want to reach]').trim();
        var count = val('aiCount') || '30';
        var where = marketName
            ? (region ? region + ', ' + marketName : marketName)
            : (region || '[your region]');

        var columns = ['ID', 'Prospect', 'Segment', 'Location', 'Business Type', 'Public Contact / Role', 'Phone', 'Email',
            'Official Website', 'Public Evidence', 'Why It May Fit', 'ICP Fit /5', 'Pain Probability /5', 'Accessibility /5',
            'Learning Value /5', 'Recommended First Contact', 'Research Source', 'Corporate Legal Status', 'Eligibility Evidence URL'];
        if (isEmail) columns = columns.concat(['Outreach Subject', 'Outreach Body', 'Follow-up Subject', 'Follow-up Body']);

        var lines = [];
        lines.push('You are a careful B2B market research assistant. Find ' + count + ' real prospective business customers for the product below.');
        lines.push('');
        lines.push('PRODUCT / INDUSTRY: ' + industry);
        lines.push('MARKET: ' + where);
        lines.push('WHO I WANT: ' + desc);
        lines.push('');
        lines.push('OUTPUT FORMAT');
        lines.push('- If you can create files, return an .xlsx workbook with one sheet named "30 Prospects" and exactly these column headers in row 1. Otherwise return a Markdown table with exactly these columns, in this order:');
        lines.push(columns.join(' | '));
        lines.push('- Do NOT add a total or priority column. I calculate those automatically.');
        if (isEmail) lines.push('- Inside a table cell, separate paragraphs with <br>. Do not use any other formatting.');
        lines.push('');
        lines.push('RESEARCH RULES');
        lines.push('- ID: a short row id like A01, A02, ...');
        lines.push('- Return only real, publicly verifiable businesses. For every required field, the "Research Source" must be a URL where that information is published.');
        lines.push('- Never guess or construct email addresses or personal names. If a value is not published, leave it blank.');
        lines.push('- In "Public Evidence" write only verified facts, each starting with "Fact:". In "Why It May Fit" write your reasoning, starting with "Hypothesis:".');
        lines.push('- Do not invent internal problems of the business. Only refer to what is public.');

        var required = [];
        if (aiFieldOn('email')) required.push('Email');
        if (aiFieldOn('website')) required.push('Official Website');
        if (aiFieldOn('evidence')) required.push('Public Evidence');
        if (aiFieldOn('source')) required.push('Research Source');
        if (aiFieldOn('legal')) required.push('Corporate Legal Status');
        var optional = [];
        if (aiFieldOn('contact')) optional.push('Public Contact / Role');
        if (aiFieldOn('phone')) optional.push('Phone');
        var skipped = [];
        if (!aiFieldOn('contact')) skipped.push('Public Contact / Role');
        if (!aiFieldOn('phone')) skipped.push('Phone');
        if (!isEmail) {
            if (!aiFieldOn('email')) skipped.push('Email');
            if (!aiFieldOn('website')) skipped.push('Official Website');
            if (!aiFieldOn('evidence')) skipped.push('Public Evidence');
            if (!aiFieldOn('legal')) skipped.push('Corporate Legal Status', 'Eligibility Evidence URL');
        }

        if (required.length) {
            lines.push('- Required for every record: Prospect, ' + required.join(', ') + '. Omit any business where a required field cannot be filled from a public source.');
        } else {
            lines.push('- Prospect is required for every record.');
        }
        if (optional.length) lines.push('- Optional (fill only when published): ' + optional.join(', ') + '.');
        if (skipped.length) lines.push('- Leave these columns empty: ' + skipped.join(', ') + '.');

        lines.push('- Score ICP Fit, Pain Probability, Accessibility and Learning Value from 0 to 5 (whole numbers), calibrated against each other: do not give the maximum by default, and end "Why It May Fit" with one short sentence that justifies the scores.');
        lines.push('    * ICP Fit /5: how closely they match my ideal customer for the product above.');
        lines.push('    * Pain Probability /5: how likely they actively feel the problem the product solves.');
        lines.push('    * Accessibility /5: how reachable the decision-maker is through a published contact.');
        lines.push('    * Learning Value /5: how much I would learn about the market by talking to them.');
        lines.push('- Prefer businesses that are realistically reachable over famous but unreachable ones.');

        if (aiFieldOn('legal')) {
            lines.push('- "Corporate Legal Status": one of: limited company, LLP, PLC, sole trader, ordinary partnership, uncertain. Put the public registry or website page that proves it in "Eligibility Evidence URL".');
        }
        if (market === 'UK') {
            lines.push('- United Kingdom: give evidence of corporate status for each record (for example the Companies House page) in "Eligibility Evidence URL". Exclude sole traders, ordinary partnerships and any record whose corporate status is uncertain.');
        }

        if (isEmail) {
            lines.push('');
            lines.push('EMAIL ADDRESS RULES');
            lines.push('- Prefer role-based business addresses that the company publishes, such as info@, sales@ or hello@ on its own domain.');
            lines.push('- Exclude personal webmail addresses (gmail.com, outlook.com, hotmail.com, yahoo.com and similar).');
            lines.push('- If you use a named person\'s business address, "Research Source" must be the exact page where that address is published.');
            lines.push('- "Research Source" is shown to the recipient as the place where we found their contact details, so it must be that page.');
            lines.push('');
            lines.push('EMAIL TEXT RULES (one personal email per business)');
            lines.push('- "Outreach Subject": plain text, at most 200 characters, specific to the business, not misleading.');
            lines.push('- "Outreach Body": plain text, about 80 to 140 words, at most 10,000 characters. Personalise it only from facts in "Public Evidence" and "Research Source". Make clear it is a short introduction to the product.');
            lines.push('- Do NOT include in the subject or body: a signature or sign-off name, a company footer, unsubscribe wording, contact details, links, web addresses or email addresses. I add the product link, my signature and the legal footer automatically, and any link in your text will be rejected.');
            lines.push('- "Follow-up Subject" and "Follow-up Body" are optional: one short, polite follow-up with the same rules. Leave them empty if unsure.');
        }

        lines.push('');
        lines.push('Return only the workbook or the table.');

        if (out) out.textContent = lines.join('\n');
    };

    window.copyAiPrompt = function () {
        var out = document.getElementById('aiPromptOut');
        var btn = document.getElementById('aiCopyBtn');
        if (!out) return;
        var blocker = aiPromptBlocker();
        if (blocker) {
            Swal.fire({ icon: 'warning', title: 'Check the market', text: blocker, confirmButtonColor: '#0D5EA6' });
            return;
        }
        var text = out.textContent;
        var done = function () {
            if (!btn) return;
            var original = btn.textContent;
            btn.textContent = 'Copied ✓';
            setTimeout(function () { btn.textContent = original; }, 1500);
        };
        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(done).catch(function () { fallbackCopy(text); done(); });
        } else {
            fallbackCopy(text);
            done();
        }
    };

    function fallbackCopy(text) {
        var ta = document.createElement('textarea');
        ta.value = text;
        ta.style.position = 'fixed';
        ta.style.opacity = '0';
        document.body.appendChild(ta);
        ta.select();
        try { document.execCommand('copy'); } catch (e) { /* ignore */ }
        document.body.removeChild(ta);
    }

    window.onImportFileChosen = function () {
        var fileInput = document.getElementById('importFile');
        var label = document.getElementById('importFileName');
        if (label) {
            label.textContent = (fileInput.files && fileInput.files.length > 0)
                ? fileInput.files[0].name
                : 'No file selected.';
        }
    };

    window.previewImport = async function () {
        var fileInput = document.getElementById('importFile');
        if (!fileInput.files || fileInput.files.length === 0) { warn('Please choose an .xlsx file first.'); return; }
        var campaignId = document.getElementById('importCampaignId').value;

        var form = new FormData();
        form.append('file', fileInput.files[0]);
        form.append('campaignId', campaignId);

        BlockUI.show('Reading workbook...');
        try {
            var response = await fetch('/Prospecting/AxPostImportPreview', {
                method: 'POST', headers: { 'RequestVerificationToken': token() }, body: form
            });
            var result = await response.json();
            BlockUI.hide();
            if (!result.success) { err(result.message); return; }
            renderPreview(result.data);
        } catch (e) { BlockUI.hide(); err('Could not read the file. Please try again.'); }
    };

    function renderPreview(data) {
        // Collapse the "Expected format" help now that the user has a real preview to focus on.
        var formatHelp = document.getElementById('formatHelp');
        if (formatHelp) formatHelp.open = false;

        document.getElementById('previewSection').style.display = 'block';
        document.getElementById('sumTotal').textContent = data.totalRows;
        document.getElementById('sumNew').textContent = data.newRows;
        document.getElementById('sumDup').textContent = data.duplicateRows;
        document.getElementById('sumInvalid').textContent = data.invalidRows;

        var fe = document.getElementById('fileErrors');
        var confirmBtn = document.getElementById('confirmImportBtn');
        if (data.fileErrors && data.fileErrors.length > 0) {
            fe.style.display = 'block';
            fe.innerHTML = data.fileErrors.map(esc).join('<br>');
            confirmBtn.disabled = true;
        } else {
            fe.style.display = 'none';
            confirmBtn.disabled = (data.validRows === 0);
        }

        // Email outreach column and counters, only when the file or the campaign is about email.
        var showEmail = !!(data.isEmailCampaign || data.hasOutreachColumns);
        document.getElementById('previewEmailHeader').style.display = showEmail ? '' : 'none';
        document.getElementById('sumDraftsCard').style.display = data.isEmailCampaign ? 'block' : 'none';
        document.getElementById('sumDrafts').textContent = data.draftsToCreate || 0;
        document.getElementById('sumRecipientDupCard').style.display = (data.recipientDuplicateRows > 0) ? 'block' : 'none';
        document.getElementById('sumRecipientDup').textContent = data.recipientDuplicateRows || 0;
        var notice = document.getElementById('outreachNotice');
        notice.style.display = data.outreachNotice ? 'block' : 'none';
        notice.textContent = data.outreachNotice || '';

        var body = document.getElementById('previewBody');
        var html = '';
        (data.rows || []).forEach(function (r) {
            var o = r.outreach;
            var skipped = !!(o && o.isSkipped);
            var state = !r.isValid
                ? '<span class="pill pill-sm pill-red">Invalid</span>'
                : skipped ? '<span class="pill pill-sm pill-amber">Skipped</span>'
                : (r.isDuplicate ? '<span class="pill pill-sm pill-blue">Update</span>' : '<span class="pill pill-sm pill-green">New</span>');
            var errNote = (!r.isValid && r.errors && r.errors.length)
                ? '<div style="font-size:11px;color:#C24A4A;">' + r.errors.map(esc).join('; ') + '</div>' : '';
            html += '<tr>' +
                '<td>' + r.rowNumber + '</td>' +
                '<td>' + esc(r.name) + errNote + '</td>' +
                '<td>' + esc(r.segment || '—') + '</td>' +
                '<td style="font-weight:700;">' + r.total + '</td>' +
                '<td><span class="pill pill-sm ' + priorityPill(r.priority) + '">' + esc(r.priority) + '</span></td>' +
                '<td>' + state + '</td>' +
                (showEmail ? '<td>' + renderOutreachCell(o) + '</td>' : '') +
                '</tr>';
        });
        body.innerHTML = html;
    }

    // Pills summarise the email outcome of a row; the notes explain each one.
    function renderOutreachCell(o) {
        if (!o) return '<span style="color:#5e7385;">—</span>';
        var pills = [];
        if (o.willCreateDraft) pills.push('<span class="pill pill-sm pill-green">Draft</span>');
        if (o.willCreateFollowUpDraft) pills.push('<span class="pill pill-sm pill-green">Follow-up</span>');
        if (o.isRecipientDuplicate) pills.push('<span class="pill pill-sm pill-amber">Same recipient</span>');
        if (o.isCompanyDuplicate) pills.push('<span class="pill pill-sm pill-amber">Same company</span>');
        if (o.isSuppressed) pills.push('<span class="pill pill-sm pill-red">Suppressed</span>');
        if (o.isFreeWebmail) pills.push('<span class="pill pill-sm pill-red">Webmail</span>');
        if (o.isEmailInvalid) pills.push('<span class="pill pill-sm pill-red">Invalid email</span>');
        if (o.hasForbiddenText) pills.push('<span class="pill pill-sm pill-red">Link in text</span>');
        if (o.hasContentConflict) pills.push('<span class="pill pill-sm pill-blue">Text kept</span>');
        if (o.addressKind) pills.push('<span class="pill pill-sm pill-grey">' + esc(o.addressKind) + '</span>');
        var notes = (o.notes && o.notes.length)
            ? '<div style="font-size:11px;color:#5e7385;margin-top:4px;">' + o.notes.map(esc).join('<br>') + '</div>' : '';
        return '<div style="display:flex;gap:4px;flex-wrap:wrap;">' + (pills.join('') || '<span style="color:#5e7385;">—</span>') + '</div>' + notes;
    }

    window.resetImport = function () {
        document.getElementById('previewSection').style.display = 'none';
        document.getElementById('importFile').value = '';
        var label = document.getElementById('importFileName');
        if (label) label.textContent = 'No file selected.';
    };

    window.confirmImport = async function () {
        var fileInput = document.getElementById('importFile');
        if (!fileInput.files || fileInput.files.length === 0) { warn('Please choose the file again.'); return; }
        var campaignId = document.getElementById('importCampaignId').value;

        var form = new FormData();
        form.append('file', fileInput.files[0]);
        form.append('campaignId', campaignId);

        BlockUI.show('Importing...');
        try {
            var response = await fetch('/Prospecting/AxPostImportConfirm', {
                method: 'POST', headers: { 'RequestVerificationToken': token() }, body: form
            });
            var result = await response.json();
            BlockUI.hide();
            if (result.success) {
                var d = result.data || {};
                Swal.fire({
                    icon: 'success', title: 'Import complete',
                    text: (d.createdCount || 0) + ' created, ' + (d.updatedCount || 0) + ' updated, ' + (d.skippedInvalidCount || 0) + ' skipped' +
                        (d.skippedRecipientDuplicateCount ? ', ' + d.skippedRecipientDuplicateCount + ' already existing recipient(s) left out' : '') +
                        ((d.draftsCreated || d.draftsUpdated) ? '. Email drafts: ' + (d.draftsCreated || 0) + ' created, ' + (d.draftsUpdated || 0) + ' updated' : '') +
                        (d.contentConflicts ? '. ' + d.contentConflicts + ' message(s) already past Draft kept their text' : '') + '.',
                    confirmButtonColor: '#0D5EA6'
                }).then(function () { window.location.href = '/Prospecting/Prospects?campaignId=' + campaignId; });
            } else { err(result.message); }
        } catch (e) { BlockUI.hide(); err('Import failed. No prospects were changed. Please try again.'); }
    };

    // ══════════════════════════════════════════════════════════
    // PROSPECT ACTIVITY VIEW — read-only, paged, filterable log
    // ══════════════════════════════════════════════════════════

    var _activityPage = 1;
    var _activityPeriod = 'last_7'; // active quick-period chip; '' once explicit dates are used

    var ACT_TYPE_PILL = {
        2: { cls: 'pill-blue', name: 'Call' },
        3: { cls: 'pill-cyan', name: 'Email' },
        4: { cls: 'pill-gold', name: 'Meeting' },
        5: { cls: 'pill-gold', name: 'Demo' },
        1: { cls: 'pill-grey', name: 'Research' },
        6: { cls: 'pill-grey', name: 'Note' },
        7: { cls: 'pill-grey', name: 'Social' },
        8: { cls: 'pill-grey', name: 'Other' }
    };

    window.initActivityLog = function () {
        // Default to the Last 7 days chip.
        var defaultChip = document.querySelector('.act-period[data-period="last_7"]');
        if (defaultChip) defaultChip.classList.add('active');
        _activityPeriod = 'last_7';
        loadActivityLog(1);
    };

    window.setActivityPeriod = function (btn, period) {
        _activityPeriod = period;
        document.querySelectorAll('.act-period').forEach(function (b) { b.classList.remove('active'); });
        if (btn) btn.classList.add('active');
        // Choosing a quick period clears any explicit date inputs.
        var df = document.getElementById('filterDateFrom'); if (df) df.value = '';
        var dt = document.getElementById('filterDateTo'); if (dt) dt.value = '';
        loadActivityLog(1);
    };

    window.applyActivityFilters = function () { loadActivityLog(1); };

    window.clearActivityFilters = function () {
        ['filterActivityType', 'filterSentiment', 'filterCity', 'filterSearch', 'filterDateFrom', 'filterDateTo']
            .forEach(function (id) { var el = document.getElementById(id); if (el) el.value = ''; });
        // Campaign filter is left as-is (it may be a deep-link scope); reset the period to Last 7 days.
        setActivityPeriod(document.querySelector('.act-period[data-period="last_7"]'), 'last_7');
    };

    window.gotoActivityPage = function (page) { loadActivityLog(page); };

    // Collects the current filter values into a URLSearchParams (shared by load + export).
    function activityFilterParams() {
        var params = new URLSearchParams();
        var campaign = val('filterCampaign'); if (campaign) params.set('campaignId', campaign);
        var type = val('filterActivityType'); if (type) params.set('activityType', type);
        var sentiment = val('filterSentiment'); if (sentiment) params.set('sentiment', sentiment);
        var city = val('filterCity'); if (city) params.set('city', city);
        var search = val('filterSearch'); if (search) params.set('search', search);
        var df = val('filterDateFrom'); var dt = val('filterDateTo');
        if (df || dt) {
            if (df) params.set('dateFrom', df);
            if (dt) params.set('dateTo', dt);
        } else {
            params.set('period', _activityPeriod || 'today');
        }
        return params;
    }

    window.exportActivityCsv = function () {
        // Navigate to the export endpoint with the current filters; it streams a CSV download.
        window.location.href = '/Prospecting/ExportProspectActivityCsv?' + activityFilterParams().toString();
    };

    async function loadActivityLog(page) {
        _activityPage = page || 1;
        var params = activityFilterParams();
        params.set('page', _activityPage);

        var body = document.getElementById('activityTableBody');
        if (body) body.innerHTML = '<tr><td colspan="9" style="text-align:center;color:#73889a;padding:24px;">Loading…</td></tr>';

        BlockUI.show('Loading activity…');
        try {
            var response = await fetch('/Prospecting/AxGetProspectActivity?' + params.toString());
            var result = await response.json();
            BlockUI.hide();
            if (!result.success) { err(result.message || 'Could not load activity.'); return; }
            renderActivitySummary(result.summary);
            renderActivityRows(result.data, result.pagination);
        } catch (e) {
            BlockUI.hide();
            if (body) body.innerHTML = '<tr><td colspan="9" style="text-align:center;color:#C24A4A;padding:24px;">Failed to load activity.</td></tr>';
        }
    }

    function renderActivitySummary(s) {
        var box = document.getElementById('activitySummary');
        if (!box) return;
        s = s || {};
        function stat(label, value) {
            return '<div class="stat"><div class="label">' + label + '</div><div class="value">' + (value || 0) + '</div></div>';
        }
        box.innerHTML =
            stat('Activities', s.total) +
            stat('Calls', s.calls) +
            stat('Emails', s.emails) +
            stat('Meetings', s.meetings) +
            stat('Follow-ups', s.followUps) +
            '<div class="stat"><div class="label">Positive / Negative</div><div class="value">' + (s.positive || 0) + ' <span style="color:#73889a;font-weight:600;">·</span> ' + (s.negative || 0) + '</div></div>';
    }

    function renderActivityRows(items, pagination) {
        var body = document.getElementById('activityTableBody');
        if (!body) return;

        if (!items || items.length === 0) {
            body.innerHTML = '<tr><td colspan="9" style="text-align:center;color:#73889a;padding:24px;">No prospect activity for these filters.</td></tr>';
            renderActivityPagination(pagination);
            return;
        }

        var html = '';
        items.forEach(function (a) {
            // When: date + time (time only shown when the occurred timestamp carries one).
            var occurred = a.occurredAtUtc ? new Date(a.occurredAtUtc) : null;
            var whenMain = occurred && !isNaN(occurred) ? fmtDate(a.occurredAtUtc) : '';
            var whenTime = '';
            if (occurred && !isNaN(occurred)) {
                var hh = occurred.getHours(), mm = occurred.getMinutes();
                if (hh !== 0 || mm !== 0) {
                    whenTime = ' <span style="color:#73889a;font-weight:600;font-size:12px;">' + String(hh).padStart(2, '0') + ':' + String(mm).padStart(2, '0') + '</span>';
                }
            }

            var pill = ACT_TYPE_PILL[a.activityType] || { cls: 'pill-grey', name: a.activityTypeName || '' };
            var typeCell = '<span class="pill pill-sm ' + pill.cls + '">' + esc(a.activityTypeName || pill.name) + '</span>';

            var outcomeCell = a.outcome ? esc(a.outcome) : '<span style="color:#73889a;">—</span>';
            if (a.isFollowUp) {
                outcomeCell += ' <span style="font-size:11px;font-weight:700;color:#C8912E;">⚑ follow-up</span>';
            }

            var signalCell = '<span style="color:#73889a;">—</span>';
            if (a.sentiment === 1) signalCell = '<span class="pill pill-sm pill-green">Positive</span>';
            else if (a.sentiment === 2) signalCell = '<span class="pill pill-sm pill-blue">Neutral</span>';
            else if (a.sentiment === 3) signalCell = '<span class="pill pill-sm pill-red">Negative</span>';

            // Next action: text + date/time + privacy-safe contact/phone icon badges (presence only).
            var nextParts = [];
            if (a.nextActionDate) {
                nextParts.push(fmtDate(a.nextActionDate) + (a.nextActionTime ? ' ' + fmtTime(a.nextActionTime) : ''));
            }
            var nextText = a.nextAction ? esc(a.nextAction) : (nextParts.length ? 'Follow up' : '');
            var nextCell;
            if (nextText) {
                var icons = nextActionBadges(a.hasNextActionContact, a.hasNextActionPhone, a.hasNextActionEmail);
                nextCell = '<span style="color:#C8912E;font-weight:700;">' + nextText + '</span>' + icons +
                    (nextParts.length ? '<div style="font-size:12px;color:#C8912E;font-weight:700;margin-top:3px;">' + esc(nextParts.join(' ')) + '</div>' : '');
            } else {
                nextCell = '<span style="color:#73889a;">—</span>';
            }

            var sub = [];
            if (a.city) sub.push(esc(a.city));
            if (a.segment) sub.push(esc(a.segment));

            // data-mobile attributes drive the ≤768px stacked-card layout (see
            // Activity.cshtml #activityTable @media block). Cell order mirrors the
            // thead: (1) When, (2) Prospect, (3) Campaign, (4) Type, (5) Outcome,
            // (6) Signal, (7) Next action, (8) By, (9) Open link.
            html += '<tr>' +
                '<td data-mobile="when" style="font-weight:700;">' + whenMain + whenTime + '</td>' +
                '<td data-mobile="prospect"><a href="/Prospecting/ProspectDetail/' + a.prospectId + '" target="_blank" rel="noopener" style="color:var(--blue);font-weight:700;">' + esc(a.prospectName) + '</a>' +
                    (sub.length ? '<div style="font-size:11px;color:#73889a;margin-top:2px;">' + sub.join(' · ') + '</div>' : '') + '</td>' +
                '<td data-mobile="hide"><span style="font-size:11px;font-weight:700;color:#0B4E89;background:rgba(13,94,166,.06);border:1px solid rgba(13,94,166,.10);border-radius:8px;padding:2px 8px;">' + esc(a.campaignName || '') + '</span></td>' +
                '<td data-mobile="type">' + typeCell + '</td>' +
                '<td data-mobile="outcome">' + outcomeCell + '</td>' +
                '<td data-mobile="signal">' + signalCell + '</td>' +
                '<td data-mobile="next">' + nextCell + '</td>' +
                '<td data-mobile="hide">' + esc(a.performedByName || '—') + '</td>' +
                '<td data-mobile="open" style="white-space:nowrap;text-align:right;"><a href="/Prospecting/ProspectDetail/' + a.prospectId + '" target="_blank" rel="noopener" class="tbl-action tbl-action--secondary">Open</a></td>' +
                '</tr>';
        });
        body.innerHTML = html;
        renderActivityPagination(pagination);
    }

    function renderActivityPagination(p) {
        var info = document.getElementById('activityPaginationInfo');
        var controls = document.getElementById('activityPaginationControls');
        if (!info || !controls) return;
        if (!p || p.totalCount === 0) { info.textContent = ''; controls.innerHTML = ''; return; }
        var from = (p.currentPage - 1) * p.pageSize + 1;
        var to = Math.min(p.currentPage * p.pageSize, p.totalCount);
        info.textContent = 'Showing ' + from + '–' + to + ' of ' + p.totalCount;
        var html = '';
        if (p.currentPage > 1) html += '<button class="btn btn-secondary" style="padding:6px 12px;font-size:13px;" onclick="gotoActivityPage(' + (p.currentPage - 1) + ')">Previous</button> ';
        if (p.currentPage < p.totalPages) html += '<button class="btn btn-secondary" style="padding:6px 12px;font-size:13px;" onclick="gotoActivityPage(' + (p.currentPage + 1) + ')">Next</button>';
        controls.innerHTML = html;
    }
})();

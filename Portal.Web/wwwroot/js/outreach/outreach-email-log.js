/**
 * Cold email outreach: Email log details dialog (read-only).
 * Platform AJAX pattern: BlockUI.show -> fetch -> BlockUI.hide -> SweetAlert2 on error.
 * Every value is inserted as text (escaped); nothing from the server is trusted as HTML.
 */
(function () {
    'use strict';

    var BLUE = '#0D5EA6';
    var lastFocus = null;

    function esc(value) {
        var span = document.createElement('span');
        span.textContent = value === null || value === undefined ? '' : String(value);
        return span.innerHTML;
    }

    function utc(iso) {
        if (!iso) return '—';
        var text = String(iso);
        if (!/[zZ]|[+-]\d\d:\d\d$/.test(text)) text += 'Z';
        var date = new Date(text);
        if (isNaN(date)) return '—';
        var months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
        var pad = function (n) { return (n < 10 ? '0' : '') + n; };
        return date.getUTCDate() + ' ' + months[date.getUTCMonth()] + ' ' + date.getUTCFullYear() + ' ' +
            pad(date.getUTCHours()) + ':' + pad(date.getUTCMinutes()) + ':' + pad(date.getUTCSeconds()) + ' UTC';
    }

    function kv(label, value) {
        return '<div class="ox-kv"><span>' + esc(label) + '</span><b>' + value + '</b></div>';
    }

    function render(d) {
        var html = '<div class="ox-two"><div>';
        html += kv('Status', esc(d.status) + (d.isDryRun ? ' <span class="pill pill-sm pill-cyan">DRY RUN</span>' : ''));
        html += kv('From', esc(d.from || '—'));
        html += kv('To', esc((d.to || []).join(', ') || '—'));
        html += kv('Subject', esc(d.subject));
        html += kv('Message-ID', esc(d.messageIdHeader || 'not sent yet'));
        html += kv('Approved', d.approvedAtUtc
            ? esc(utc(d.approvedAtUtc) + (d.approvedBy ? ' · ' + d.approvedBy : '') + (d.approvalKind ? ' · ' + d.approvalKind : ''))
            : 'not approved');
        html += kv('Policy version at approval', esc(d.approvedPolicyVersion ? 'v' + d.approvedPolicyVersion : 'none'));
        html += kv('Last server reply', esc(d.lastServerResponse || '—'));
        if (d.statusReason) html += kv('Recorded reason', esc(d.statusReason));
        html += '<div class="ox-actions"><a class="btn btn-secondary btn-sm" href="/Prospecting/ProspectDetail/' + encodeURIComponent(d.prospectId) + '">Open prospect</a></div>';
        html += '</div><div><div class="ox-section-label">History</div>';
        (d.history || []).forEach(function (step) {
            html += '<div class="ox-check"><span class="ox-tick ok">&check;</span><div><b>' + esc(step.label) + '</b>' +
                '<div class="ox-small ox-muted">' + esc(utc(step.atUtc) + (step.detail ? ' · ' + step.detail : '')) + '</div></div></div>';
        });
        html += '</div></div>';

        if (d.waiting && d.waiting.length) {
            html += '<div class="ox-note warn" style="margin-top:14px;"><b>Why it has not been sent yet</b><ul style="margin:6px 0 0 18px;">';
            d.waiting.forEach(function (line) { html += '<li>' + esc(line) + '</li>'; });
            html += '</ul></div>';
        }

        html += '<div class="ox-section-label" style="margin-top:18px;">Send attempts</div>';
        if (!d.attempts || d.attempts.length === 0) {
            html += '<div class="ox-small ox-muted">No send attempt yet.</div>';
        } else {
            html += '<div class="ox-table-wrap"><table class="data-table"><thead><tr><th style="text-align:right;">#</th><th>Time (UTC)</th><th>Reached</th><th>Reply</th><th>Server response</th><th>Rule</th><th>Decision</th></tr></thead><tbody>';
            d.attempts.forEach(function (a) {
                var reply = [a.smtpReplyCode, a.enhancedStatusCode].filter(function (v) { return v !== null && v !== undefined && v !== ''; }).join(' · ');
                html += '<tr><td style="text-align:right;">' + esc(a.attemptNumber) + '</td><td class="ox-small">' + esc(utc(a.attemptedAtUtc)) +
                    '</td><td>' + esc(a.step) + '</td><td>' + esc(reply || '—') + '</td><td class="ox-small ox-muted">' + esc(a.responseText || '—') +
                    '</td><td class="ox-small">' + esc(a.rule || '—') + '</td><td>' + esc(a.decision) + '</td></tr>';
            });
            html += '</tbody></table></div>';
        }

        html += '<div class="ox-note">"Accepted" means the mail server took the email. It does not prove it reached the inbox. Server responses are shortened and never show passwords or tokens.</div>';
        return html;
    }

    window.oxShowEmailDetail = async function (messageId) {
        BlockUI.show('Loading...');
        try {
            var response = await fetch('/Outreach/AxGetEmailLogDetail?messageId=' + encodeURIComponent(messageId), { headers: { 'Accept': 'application/json' } });
            var result = await response.json();
            BlockUI.hide();
            if (!result.success) {
                Swal.fire({ icon: 'error', title: 'Error', text: result.message || 'The details could not be loaded.', confirmButtonColor: BLUE });
                return;
            }
            document.getElementById('emailDetailBody').innerHTML = render(result.data);
            lastFocus = document.activeElement;
            var modal = document.getElementById('emailDetailModal');
            modal.style.display = 'flex';
            var close = modal.querySelector('button');
            if (close) close.focus();
        } catch (e) {
            BlockUI.hide();
            Swal.fire({ icon: 'error', title: 'Error', text: 'An unexpected error occurred.', confirmButtonColor: BLUE });
        }
    };

    window.oxCloseEmailDetail = function () {
        document.getElementById('emailDetailModal').style.display = 'none';
        if (lastFocus && lastFocus.focus) lastFocus.focus();
    };

    document.addEventListener('keydown', function (event) {
        var modal = document.getElementById('emailDetailModal');
        if (event.key === 'Escape' && modal && modal.style.display === 'flex') window.oxCloseEmailDetail();
    });

    document.addEventListener('click', function (event) {
        if (event.target === document.getElementById('emailDetailModal')) window.oxCloseEmailDetail();
    });
})();

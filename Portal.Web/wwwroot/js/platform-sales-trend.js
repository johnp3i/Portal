// ============================================================================
// Platform Sales — monthly trend card (stacked bars: net per month per platform).
//
//   - Collapsed by default; expand/collapse state is remembered in localStorage.
//   - Data loads the first time the card is expanded (collapsed costs nothing).
//   - Follows the platform and search filters of the page, not the date range.
//   - Chart.js is the self-hosted copy loaded by the view (no third-party CDN).
// ============================================================================
(function () {
    'use strict';

    var STORAGE_KEY = 'platformSalesTrend_expanded';
    var PALETTE = ['#0D5EA6', '#57B8E8', '#129867', '#C8912E', '#8E6BBE', '#C24A4A', '#5E7385', '#17A2B8'];

    var section = document.getElementById('platformSalesTrendSection');
    if (!section) return;

    var toggleBtn = document.getElementById('platformSalesTrendToggle');
    var body = document.getElementById('platformSalesTrendBody');
    var spinner = document.getElementById('platformSalesTrendSpinner');
    var errorBox = document.getElementById('platformSalesTrendError');
    var emptyBox = document.getElementById('platformSalesTrendEmpty');
    var canvas = document.getElementById('platformSalesTrendChart');
    var currency = section.getAttribute('data-currency') || '';

    var chart = null;
    var hasLoaded = false;

    function isOpen() { return section.classList.contains('is-open'); }

    function setOpen(open) {
        section.classList.toggle('is-open', open);
        body.style.display = open ? 'block' : 'none';
        try { localStorage.setItem(STORAGE_KEY, open ? '1' : '0'); } catch (e) { /* ignore */ }
        if (open && !hasLoaded) load();
    }

    toggleBtn.addEventListener('click', function () { setOpen(!isOpen()); });

    function formatMoney(value) {
        var n = Number(value) || 0;
        return currency + n.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    }

    function buildUrl() {
        var params = [];
        ['platform', 'range', 'date-from', 'date-to', 'search'].forEach(function (key) {
            var value = section.getAttribute('data-' + key);
            if (value) {
                var name = key.replace(/-([a-z])/g, function (m, c) { return c.toUpperCase(); });
                params.push(encodeURIComponent(name) + '=' + encodeURIComponent(value));
            }
        });
        return '/PlatformSales/AxGetMonthlyTrend' + (params.length ? '?' + params.join('&') : '');
    }

    function load() {
        spinner.style.display = 'flex';
        errorBox.style.display = 'none';
        emptyBox.style.display = 'none';
        canvas.parentElement.style.display = 'none';

        fetch(buildUrl())
            .then(function (r) { return r.json(); })
            .then(function (result) {
                spinner.style.display = 'none';
                if (!result || !result.success || !result.data) {
                    showError((result && result.message) || 'Could not load the monthly trend.');
                    return;
                }
                hasLoaded = true;
                render(result.data);
            })
            .catch(function () {
                spinner.style.display = 'none';
                showError('Could not load the monthly trend. Please try again.');
            });
    }

    function showError(message) {
        errorBox.textContent = message;
        errorBox.style.display = 'block';
    }

    function render(data) {
        var series = data.series || [];
        var hasData = series.some(function (s) {
            return (s.data || []).some(function (v) { return Number(v) > 0; });
        });

        if (!hasData) {
            emptyBox.style.display = 'block';
            if (chart) { chart.destroy(); chart = null; }
            return;
        }

        canvas.parentElement.style.display = 'block';
        if (chart) chart.destroy();

        chart = new Chart(canvas, {
            type: 'bar',
            data: {
                labels: data.labels || [],
                datasets: series.map(function (s, i) {
                    return {
                        label: s.name,
                        data: (s.data || []).map(Number),
                        backgroundColor: PALETTE[i % PALETTE.length],
                        borderWidth: 0,
                        borderRadius: 4,
                        maxBarThickness: 46
                    };
                })
            },
            options: {
                responsive: true,
                maintainAspectRatio: false,
                interaction: { mode: 'index', intersect: false },
                plugins: {
                    legend: { position: 'bottom', labels: { boxWidth: 12, font: { size: 12 } } },
                    tooltip: {
                        callbacks: {
                            label: function (ctx) { return ctx.dataset.label + ': ' + formatMoney(ctx.parsed.y); }
                        }
                    }
                },
                scales: {
                    x: { stacked: true, grid: { display: false } },
                    y: {
                        stacked: true,
                        beginAtZero: true,
                        ticks: { callback: function (v) { return formatMoney(v); } }
                    }
                }
            }
        });
    }

    // Initial state: collapsed unless the user left it open last time.
    var stored = null;
    try { stored = localStorage.getItem(STORAGE_KEY); } catch (e) { /* ignore */ }
    setOpen(stored === '1');
})();

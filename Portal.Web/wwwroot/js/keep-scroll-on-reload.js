/*
 * Keeps the reader's place when a page reloads itself after a save (window.location.reload()).
 * It remembers the card (<section>) of the last click and where it was on screen, and after the
 * reload scrolls that same card back to the same spot. Anchoring to the card, not to a pixel
 * offset, keeps the place even when content above it grew or shrank (for example a new timeline
 * entry). Only same-URL reloads within a minute are restored; normal navigation is untouched.
 */
(function () {
    'use strict';

    var STORAGE_KEY = 'keepScrollOnReload';
    var MAX_AGE_MS = 60000;
    var lastSection = null;

    function pageKey() { return window.location.pathname + window.location.search; }

    function sections() { return Array.prototype.slice.call(document.querySelectorAll('section')); }

    document.addEventListener('click', function (event) {
        var target = event.target;
        var section = target && target.closest ? target.closest('section') : null;
        if (section) lastSection = section;
    }, true);

    window.addEventListener('beforeunload', function () {
        try {
            var state = { key: pageKey(), at: Date.now(), y: window.scrollY, index: -1, top: 0 };
            if (lastSection && document.body.contains(lastSection)) {
                state.index = sections().indexOf(lastSection);
                state.top = lastSection.getBoundingClientRect().top;
            }
            sessionStorage.setItem(STORAGE_KEY, JSON.stringify(state));
            // Stop the browser's own restore from fighting ours on the reload.
            if ('scrollRestoration' in history) history.scrollRestoration = 'manual';
        } catch (e) {
            // Private mode or storage full: the page simply reloads at the top.
        }
    });

    function isReload() {
        var entries = window.performance && performance.getEntriesByType ? performance.getEntriesByType('navigation') : [];
        return entries.length > 0 && entries[0].type === 'reload';
    }

    function readState() {
        try {
            var raw = sessionStorage.getItem(STORAGE_KEY);
            if (!raw) return null;
            var state = JSON.parse(raw);
            if (!state || state.key !== pageKey() || Date.now() - state.at > MAX_AGE_MS) return null;
            return state;
        } catch (e) {
            return null;
        }
    }

    function restore(state) {
        var list = sections();
        var section = state.index >= 0 && state.index < list.length ? list[state.index] : null;
        var y = section
            ? section.getBoundingClientRect().top + window.scrollY - state.top
            : state.y;
        window.scrollTo(0, Math.max(0, y));
    }

    var state = isReload() ? readState() : null;
    try { sessionStorage.removeItem(STORAGE_KEY); } catch (e) { /* ignore */ }
    if ('scrollRestoration' in history) history.scrollRestoration = 'auto';
    if (!state) return;

    // Once when the markup is ready, and again after images and fonts settle the layout.
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () { restore(state); });
    } else {
        restore(state);
    }
    window.addEventListener('load', function () {
        restore(state);
        setTimeout(function () { restore(state); }, 150);
    });
})();

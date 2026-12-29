// Global keyboard shortcut layer for the Tralanz document surfaces.
// Only explicitly registered combinations are intercepted, and only when the
// active page has a matching [data-citus-hotkey] handler. Browser defaults
// (Ctrl+R, F5, Ctrl+T, ...) and ordinary editing keys are never intercepted.
(function () {
    'use strict';

    var initialized = false;

    function actionForEvent(e) {
        var key = e.key;
        var ctrlOrMeta = e.ctrlKey || e.metaKey;
        var alt = e.altKey;
        var shift = e.shiftKey;

        if (ctrlOrMeta && !alt && !shift) {
            if (key === 's' || key === 'S') return 'save-draft';
            if (key === 'Enter') return 'post';
        }
        if (alt && !ctrlOrMeta && !shift && (key === 'n' || key === 'N')) return 'add-line';
        if (!ctrlOrMeta && !alt && !shift) {
            if (key === 'F2') return 'focus-find';
            if (key === 'Escape') return 'close-overlay';
        }
        return null;
    }

    function enabledHandler(action) {
        var el = document.querySelector('[data-citus-hotkey="' + action + '"]');
        if (!el) return null;
        if (el.disabled || el.getAttribute('aria-disabled') === 'true') return null;
        return el;
    }

    function handleKeyDown(e) {
        if (e.defaultPrevented) return;
        var action = actionForEvent(e);
        if (!action) return;

        // The JE line grid owns Ctrl/Cmd+Enter and Alt+N on its own inputs via
        // Blazor @onkeydown; avoid double handling from the global listener.
        if ((action === 'post' || action === 'add-line') &&
            e.target && e.target.closest && e.target.closest('.citus-journal-lines__row')) {
            return;
        }

        if (action === 'focus-find') {
            if (!document.querySelector('.citus-journal-lines__row, [data-citus-find]')) return;
            var input = document.querySelector('[data-citus-find]') ||
                document.querySelector('.citus-journal-lines__row input');
            if (input) {
                e.preventDefault();
                input.focus();
            }
            return;
        }

        var handler = enabledHandler(action);
        if (!handler || handler.tagName !== 'BUTTON') return;

        e.preventDefault();
        handler.click();
    }

    window.citusInitHotkeys = function () {
        if (initialized) return;
        initialized = true;
        document.addEventListener('keydown', handleKeyDown);
    };

    window.citusInitHotkeys();
})();

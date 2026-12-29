// Journal Entry line-grid keyboard navigation, tabular paste, and browser-local
// draft persistence. No accounting state is written here — the backend Posting
// Engine remains the only source of accounting truth.
(function () {
    'use strict';

    var DRAFT_PREFIX = 'citus.je-draft.';

    // Focus the input for (row, field). field ∈ {account, debit, credit, description}.
    window.citusFocusJeCell = function (row, field) {
        var rowEl = document.querySelector('.citus-journal-lines__row[data-je-row="' + row + '"]');
        var target = field === 'account'
            ? (rowEl ? rowEl.querySelector('input') : null)
            : document.querySelector('.citus-journal-lines__row input[data-je-row="' + row + '"][data-je-field="' + field + '"]');
        if (!target) {
            target = rowEl ? rowEl.querySelector('input') : null;
        }
        if (target) {
            target.focus();
            try {
                var len = target.value ? target.value.length : 0;
                target.setSelectionRange(len, len);
            } catch (_) { /* no-op */ }
        }
    };

    // Intercept only multi-cell / multi-row clipboard paste into the grid.
    window.citusBindJePaste = function (container, dotnetRef) {
        if (!container || container.dataset.citusPasteBound === 'true') return;
        container.dataset.citusPasteBound = 'true';
        container.addEventListener('paste', function (e) {
            var text = e.clipboardData && e.clipboardData.getData('text/plain');
            if (!text || (text.indexOf('\t') < 0 && text.indexOf('\n') < 0)) return;
            e.preventDefault();
            dotnetRef.invokeMethodAsync('OnJournalPaste', text);
        });
    };

    window.citusSaveJeDraft = function (companyId, json) {
        try {
            localStorage.setItem(DRAFT_PREFIX + companyId, json);
            return true;
        } catch (_) {
            return false;
        }
    };

    window.citusLoadJeDraft = function (companyId) {
        try {
            return localStorage.getItem(DRAFT_PREFIX + companyId);
        } catch (_) {
            return null;
        }
    };

    window.citusClearJeDraft = function (companyId) {
        try {
            localStorage.removeItem(DRAFT_PREFIX + companyId);
        } catch (_) { /* no-op */ }
    };
})();

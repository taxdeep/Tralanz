// Journal Entry line-grid keyboard navigation (P5, UI audit).
// Focuses the DEBIT / CREDIT / DESCRIPTION cell of a given line so the
// operator can flow down the grid with Enter without leaving the keyboard.
(function () {
    'use strict';

    // Focus the cell input for (row, field). field ∈ {debit, credit, description}.
    window.citusFocusJeCell = function (row, field) {
        // Rows are rendered in document order; find the row by data-je-row.
        var inputs = document.querySelectorAll('.citus-journal-lines__row input[data-je-row]');
        var target = null;
        for (var i = 0; i < inputs.length; i++) {
            var el = inputs[i];
            if (el.getAttribute('data-je-row') === String(row) &&
                el.getAttribute('data-je-field') === field) {
                target = el;
                break;
            }
        }
        if (target) {
            target.focus();
            // Place caret at the end.
            var len = target.value ? target.value.length : 0;
            try { target.setSelectionRange(len, len); } catch (_) { /* no-op */ }
        }
    };
})();

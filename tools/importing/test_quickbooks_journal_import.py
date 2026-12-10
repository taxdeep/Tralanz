import csv
from decimal import Decimal
from pathlib import Path
import tempfile
import unittest

from quickbooks_journal_import import parse_journal, prepare_accounts


class JournalImportValidationTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.path = Path(self.directory.name) / 'journal.csv'
        self.header = [''] * 38
        for index, label in {1: 'Transaction date', 6: 'Distribution account number',
                             10: 'Line currency', 22: 'Foreign debit', 23: 'Foreign credit'}.items():
            self.header[index] = label

    def line(self, debit='', credit='', tx_debit='', tx_credit='', currency='USD'):
        row = [''] * 38
        for index, value in {1: '29/03/2026', 2: 'Payment', 4: 'Customer',
                             5: 'Description, with comma\nand newline', 6: '113109',
                             7: 'Bank', 8: debit, 9: credit, 10: currency,
                             22: tx_debit, 23: tx_credit, 24: '1.39', 36: 'Bank'}.items():
            row[index] = value
        return row

    def write(self, rows):
        with self.path.open('w', encoding='utf-8-sig', newline='') as stream:
            csv.writer(stream).writerows([[], [], [], [], self.header, *rows])

    def test_retains_multiline_descriptions_and_native_cent_rounded_to_zero(self):
        self.write([['8335'], self.line('1.39', '', '1.00'),
                    self.line('', '1.39', '', '0.99'), self.line('', '', '', '0.01')])
        _, entries = parse_journal(self.path)
        self.assertEqual(len(entries[0]['lines']), 3)
        self.assertIn('\n', entries[0]['lines'][0]['row'][5])
        self.assertEqual(entries[0]['lines'][2]['tx_credit'], Decimal('.01'))
        self.assertEqual(entries[0]['rate'], Decimal('1.3900000000'))

    def test_rejects_base_imbalance(self):
        self.write([['8335'], self.line('1.39', '', '1'), self.line('', '1.38', '', '1')])
        with self.assertRaisesRegex(ValueError, 'Unbalanced debit'):
            parse_journal(self.path)

    def test_rejects_native_imbalance(self):
        self.write([['8335'], self.line('1.39', '', '1'), self.line('', '1.39', '', '.99')])
        with self.assertRaisesRegex(ValueError, 'Unbalanced tx_debit'):
            parse_journal(self.path)

    def test_rejects_duplicate_source_identity(self):
        self.write([['8335'], self.line(), ['8335'], self.line()])
        with self.assertRaisesRegex(ValueError, 'Duplicate source'):
            parse_journal(self.path)

    def test_allows_cad_tagged_fx_line_with_zero_native_amount(self):
        self.write([['8335'], self.line('1.40', '', '1'),
                    self.line('', '1.39', '', '1'), self.line('', '.01', currency='CAD')])
        _, entries = parse_journal(self.path)
        self.assertEqual(entries[0]['currency'], 'USD')
        self.assertEqual(sum(x['credit'] for x in entries[0]['lines']), Decimal('1.40'))

    def test_rejects_unmapped_financial_account(self):
        self.write([['8335'], self.line('1.39', '', '1'), self.line('', '1.39', '', '1')])
        _, entries = parse_journal(self.path)
        chart = Path(self.directory.name) / 'accounts.csv'
        with chart.open('w', encoding='utf-8', newline='') as stream:
            csv.writer(stream).writerows([[], [], [], []])
        # A code may be recovered from a deleted account's complete source name;
        # an unidentified name must stop the import rather than guess its code.
        with self.assertRaisesRegex(ValueError, 'Cannot recover historical account identity'):
            prepare_accounts(chart, entries)


if __name__ == '__main__':
    unittest.main()

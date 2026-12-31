import csv
from decimal import Decimal
from pathlib import Path
import tempfile
import unittest

from wave_ledger_import import (
    ACCOUNT_TARGETS,
    NEW_ACCOUNTS,
    classify,
    parse_bills,
    parse_ledger,
    parse_parties,
)

HEADER = [
    'Transaction ID', 'Transaction Date', 'Account Name', 'Transaction Description',
    'Transaction Line Description', 'Amount (One column)', ' ',
    'Debit Amount (Two Column Approach)', 'Credit Amount (Two Column Approach)',
    'Other Accounts for this Transaction', 'Customer', 'Vendor', 'Invoice Number',
    'Bill Number', 'Notes / Memo', 'Amount Before Sales Tax', 'Sales Tax Amount',
    'Sales Tax Name', 'Transaction Date Added', 'Transaction Date Last Modified',
    'Account Group', 'Account Type', 'Account ID',
]


def row(source_id, account, account_type, debit='', credit='', *, date='2022-04-01',
        description='', customer='', vendor='', invoice='', bill='', group='Asset'):
    return [source_id, date, account, description, '', '', '', debit, credit, '',
            customer, vendor, invoice, bill, '', '', '', '', '2023-01-01', '2023-01-01',
            group, account_type, '']


class WaveLedgerImportParserTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.path = Path(self.directory.name) / 'accounting.csv'

    def write(self, rows):
        with self.path.open('w', encoding='utf-8-sig', newline='') as stream:
            csv.writer(stream).writerows([HEADER, *rows])

    def test_classifies_bill_invoice_expense_and_zero_invoice(self):
        self.write([
            row('100', 'Professional Fees', 'Operating Expense', debit='5000', description='Arnold - Bill 1',
                vendor='Arnold', bill='1', group='Expense'),
            row('100', 'Accounts Payable', 'System Payable Bill', credit='5000', description='Arnold - Bill 1',
                vendor='Arnold', bill='1', group='Liability'),
            row('200', 'Accounts Receivable', 'System Receivable Invoice', debit='100', description='INV 1',
                customer='Chipsemi', invoice='INV1'),
            row('200', 'Sales', 'Income', credit='100', description='INV 1', customer='Chipsemi', invoice='INV1',
                group='Income'),
            row('300', 'Bank Service Charges', 'Operating Expense', debit='7', description='Bank Fee',
                group='Expense'),
            row('300', 'CIBC-USD', 'Cash and Bank', credit='7', description='Bank Fee'),
            row('400', 'Sales', 'Income', credit='0', description='Zero invoice', customer='Baysemi', invoice='Z1',
                group='Income'),
            row('400', 'Accounts Receivable', 'System Receivable Invoice', debit='0', description='Zero invoice',
                customer='Baysemi', invoice='Z1'),
        ])
        _, entries = parse_ledger(self.path)
        self.assertEqual([entry['kind'] for entry in entries],
                         ['bill', 'invoice', 'expense', 'invoice'])
        self.assertEqual(entries[0]['party'], 'Arnold')
        self.assertEqual(entries[0]['bill_number'], '1')
        self.assertEqual(entries[2]['party'], '')
        zero = entries[3]
        self.assertEqual(sum(line['debit'] + line['credit'] for line in zero['lines']), Decimal(0))

    def test_rejects_unbalanced_group(self):
        self.write([
            row('100', 'Bank Service Charges', 'Operating Expense', debit='7', group='Expense'),
            row('100', 'CIBC-USD', 'Cash and Bank', credit='6'),
        ])
        with self.assertRaisesRegex(ValueError, 'Unbalanced group 100'):
            parse_ledger(self.path)

    def test_rejects_mixed_counterparties(self):
        self.write([
            row('100', 'Bank Service Charges', 'Operating Expense', debit='7', vendor='Arnold', group='Expense'),
            row('100', 'CIBC-USD', 'Cash and Bank', credit='7', customer='Chipsemi'),
        ])
        with self.assertRaisesRegex(ValueError, 'mixes counterparties'):
            parse_ledger(self.path)

    def test_rejects_invalid_header(self):
        with self.path.open('w', encoding='utf-8-sig', newline='') as stream:
            csv.writer(stream).writerows([['Transaction ID'], []])
        with self.assertRaisesRegex(ValueError, 'Ledger column 1'):
            parse_ledger(self.path)

    def test_party_export_defaults_currency_to_base(self):
        path = Path(self.directory.name) / 'customers.csv'
        with path.open('w', encoding='utf-8-sig', newline='') as stream:
            csv.writer(stream).writerows([
                ['customer_name', 'email', 'customer_currency'],
                ['Chipsemi Semiconductor (Hong Kong) Co.,Ltd.', '', ''],
                ['Baysemi Technology Co., Ltd', '', 'USD'],
            ])
        parties = parse_parties(path, 'customer_name', 'customer_currency', 'customer')
        self.assertEqual([party['currency'] for party in parties], ['USD', 'USD'])

    def test_bill_items_group_by_vendor_and_invoice_number(self):
        path = Path(self.directory.name) / 'bill_items.csv'
        with path.open('w', encoding='utf-8-sig', newline='') as stream:
            csv.writer(stream).writerows([
                ['vendor', 'description', 'invoice_num', 'po_so', 'account', 'product', 'amount',
                 'quantity', 'bill_date', 'currency', 'due_date', 'taxes'],
                ['Omnisolu-USD', '', 'OMNI2021', '', 'Professional Fees', '', '1000', '1', '2021-12-31', 'CAD',
                 '2022-10-21', 'GST'],
                ['Omnisolu-USD', '', 'OMNI2021', '', 'Office Supplies', '', '300', '1', '2021-12-31', 'CAD',
                 '2022-10-21', ''],
            ])
        bills = parse_bills(path)
        self.assertEqual(list(bills), [('Omnisolu-USD', 'OMNI2021')])
        self.assertEqual(len(bills[('Omnisolu-USD', 'OMNI2021')]['lines']), 2)
        self.assertEqual(bills[('Omnisolu-USD', 'OMNI2021')]['taxes'], {'GST'})

    def test_chart_mapping_covers_every_new_account(self):
        created = {code for code, _, _, _ in NEW_ACCOUNTS}
        self.assertTrue(created <= set(ACCOUNT_TARGETS.values()))
        self.assertEqual(len(set(ACCOUNT_TARGETS.values())), len(ACCOUNT_TARGETS))
        self.assertEqual(len(created), len(NEW_ACCOUNTS))

    def test_classify_rejects_payable_group_without_control_side(self):
        with self.assertRaisesRegex(ValueError, 'Payable group'):
            classify([{'account_name': 'GST', 'account_type': 'System Payable Bill',
                       'debit': Decimal(1), 'credit': Decimal(0)},
                      {'account_name': 'Cash', 'account_type': 'Cash and Bank',
                       'debit': Decimal(0), 'credit': Decimal(1)}])


if __name__ == '__main__':
    unittest.main()

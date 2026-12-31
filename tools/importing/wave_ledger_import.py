"""Import a Wave Accounting ledger export into the native GL, atomically.

Source files (Wave "Accounting" CSV exports):

* ``--journal``    transactions export: Transaction ID, Transaction Date,
                   Account Name, Debit/Credit Amount (Two Column Approach),
                   Customer, Vendor, Invoice/Bill Number, Account Group,
                   Account Type.
* ``--customers``  customer export (customer_name, customer_currency, ...).
* ``--vendors``    vendor export (vendor_name, vendor_currency, ...).
* ``--bills``      bill-item export (vendor, invoice_num, account, amount,
                   bill_date, currency, taxes); used as a cross-check and
                   provenance for the bills already posted in the ledger.

The export is in the source company's home currency and carries no second
currency column, so every posting is imported with transaction currency equal
to base currency and ``exchange_rate = 1``.  When the target company is still
on a different, empty base currency, ``--switch-base-currency-from`` moves the
company, its primary book, its chart and its settings to the export currency
inside the same transaction; the previous configuration is recorded in the
audit log.

Only the general ledger and counterparty master data are created.  Bills,
invoices and payments are already part of the exported ledger; they are
provenanced by the export files and must be attached to these journal IDs
later rather than posted a second time.

Default execution rolls the whole transaction back.  ``--commit`` is the
explicit write switch.  Run on the database host as an administrative
PostgreSQL OS account using peer authentication.
"""
from __future__ import annotations

import argparse
import collections
import csv
import datetime as dt
from decimal import Decimal
import hashlib
import json
from pathlib import Path
import re
import uuid

D = Decimal
ZERO = D(0)
NS = uuid.UUID('9c7c3a52-6a41-4d5f-9d1c-0f9dc1e2a7b3')
TARGET_BASE_CURRENCY = 'USD'

LEDGER_HEADER = {0: 'Transaction ID', 1: 'Transaction Date', 2: 'Account Name',
                7: 'Debit Amount (Two Column Approach)',
                8: 'Credit Amount (Two Column Approach)',
                10: 'Customer', 11: 'Vendor', 12: 'Invoice Number', 13: 'Bill Number',
                14: 'Notes / Memo', 20: 'Account Group', 21: 'Account Type'}

# Wave ledger account -> target chart code on the company's CA small-business
# template.  Accounts whose Wave equivalent is absent from the template are
# added by NEW_ACCOUNTS below and must be listed here as well.
ACCOUNT_TARGETS = {
    'Accounting Fees': '66800',
    'Accounts Payable': '20000',
    'Accounts Receivable': '11000',
    'Advertising & Promotion': '60000',
    'Bank Service Charges': '60400',
    'BMO CAD Chequing': '10220',
    'BMO-USD': '10210',
    'CIBC-USD': '10200',
    'Deposit': '13100',
    'GST': '13700',
    'Interest Expense': '63400',
    'Interest Income': '49200',
    'Loan - Airbeam': '18750',
    'Loan - Baysemi': '18760',
    'Loan - Omni': '24100',
    'Office Supplies': '64900',
    'Professional Fees': '66700',
    'Sales': '47900',
    'Shareholder Loan - Arnold': '24000',
    'Transfer Clearing': '12100',
    'Travel Expense': '68400',
}

# (code, name, root_type, detail_type) added to the target chart; codes sit in
# the same families as the template accounts they extend.
NEW_ACCOUNTS = [
    ('10200', 'CIBC-USD', 'asset', 'bank'),
    ('10210', 'BMO-USD', 'asset', 'bank'),
    ('10220', 'BMO CAD Chequing', 'asset', 'bank'),
    ('12100', 'Transfer Clearing', 'asset', 'other_asset'),
    ('18750', 'Loan - Airbeam', 'asset', 'other_asset'),
    ('18760', 'Loan - Baysemi', 'asset', 'other_asset'),
    ('24100', 'Loan - Omni', 'liability', 'shareholder_loan'),
    ('49200', 'Interest Income', 'revenue', 'other_income'),
    ('66800', 'Accounting Fees', 'expense', 'professional_fees'),
]

# Source type prefix recorded on journal_entries: wave_bill, wave_bill_payment,
# wave_invoice, wave_payment, wave_expense, wave_transfer, wave_journal.
KINDS = ('bill', 'bill_payment', 'invoice', 'payment', 'expense', 'transfer', 'journal')


def money(text: str) -> Decimal:
    value = (text or '').strip().replace(',', '').replace('$', '')
    if not value:
        return ZERO
    if value.startswith('(') and value.endswith(')'):
        value = '-' + value[1:-1]
    return D(value)


def stable_id(company: str, kind: str, key: str) -> uuid.UUID:
    return uuid.uuid5(NS, f'{company}/{kind}/{key}')


def read_csv(path: Path) -> list[list[str]]:
    with path.open(encoding='utf-8-sig', newline='') as stream:
        return list(csv.reader(stream))


def classify(lines: list[dict]) -> str:
    types = {line['account_type'] for line in lines}
    if 'System Payable Bill' in types:
        payable = [line for line in lines if line['account_name'] == 'Accounts Payable']
        if sum((line['credit'] for line in payable), ZERO) > ZERO:
            return 'bill'
        if sum((line['debit'] for line in payable), ZERO) > ZERO:
            return 'bill_payment'
        raise ValueError('Payable group without an Accounts Payable side')
    if 'System Receivable Invoice' in types:
        receivable = [line for line in lines if line['account_name'] == 'Accounts Receivable']
        if sum((line['debit'] for line in receivable), ZERO) > ZERO:
            return 'invoice'
        if sum((line['credit'] for line in receivable), ZERO) > ZERO:
            return 'payment'
        # Zero-value invoice: the header is retained, financial lines omitted.
        return 'invoice'
    if 'Transfers' in types:
        return 'transfer'
    if types == {'Cash and Bank', 'Operating Expense'}:
        return 'expense'
    return 'journal'


def parse_ledger(path: Path) -> tuple[list[str], list[dict]]:
    records = read_csv(path)
    if not records:
        raise ValueError('Ledger export is empty')
    header = records[0]
    for index, name in LEDGER_HEADER.items():
        if len(header) <= index or header[index] != name:
            raise ValueError(f'Ledger column {index} must be {name!r}')
    groups: dict[str, list[list[str]]] = collections.OrderedDict()
    for record_number, row in enumerate(records[1:], 2):
        if not row or not any(value.strip() for value in row):
            continue
        if len(row) != len(header):
            raise ValueError(f'Incorrect field count at record {record_number}')
        source_id = row[0].strip()
        if not source_id.isdigit():
            raise ValueError(f'Invalid transaction id at record {record_number}')
        groups.setdefault(source_id, []).append(row)

    entries = []
    for source_id, rows in groups.items():
        dates = {row[1].strip() for row in rows}
        if len(dates) != 1:
            raise ValueError(f'Group {source_id} mixes transaction dates')
        try:
            date = dt.datetime.strptime(rows[0][1].strip(), '%Y-%m-%d').date()
        except ValueError as ex:
            raise ValueError(f'Invalid transaction date in group {source_id}') from ex
        customers = {row[10].strip() for row in rows if row[10].strip()}
        vendors = {row[11].strip() for row in rows if row[11].strip()}
        if len(customers) > 1 or len(vendors) > 1 or (customers and vendors):
            raise ValueError(f'Group {source_id} mixes counterparties')
        lines = []
        for position, row in enumerate(rows, 1):
            debit = money(row[7])
            credit = money(row[8])
            if debit < 0 or credit < 0 or (debit and credit):
                raise ValueError(f'Invalid debit/credit sides in group {source_id} line {position}')
            lines.append({'position': position, 'account_name': row[2].strip(),
                          'account_group': row[20].strip(), 'account_type': row[21].strip(),
                          'debit': debit, 'credit': credit,
                          'description': (row[4] or '').strip() or (row[3] or '').strip(),
                          'row': row})
        if sum((line['debit'] - line['credit'] for line in lines), ZERO) != 0:
            raise ValueError(f'Unbalanced group {source_id}')
        party_type = 'customer' if customers else ('vendor' if vendors else '')
        entry = {
            'source_id': source_id,
            'date': date,
            'description': next((row[3].strip() for row in rows if row[3].strip()), ''),
            'party_type': party_type,
            'party': next(iter(customers or vendors), ''),
            'invoice_number': next((row[12].strip() for row in rows if row[12].strip()), ''),
            'bill_number': next((row[13].strip() for row in rows if row[13].strip()), ''),
            'lines': lines,
        }
        entry['kind'] = classify(lines)
        entry['fingerprint'] = hashlib.sha256(json.dumps(
            [line['row'] for line in lines], ensure_ascii=False, separators=(',', ':')).encode()).hexdigest()
        entries.append(entry)
    if len(groups) != len(entries):
        raise ValueError('Duplicate source transaction groups')
    return header, entries


def parse_parties(path: Path, name_column: str, currency_column: str, label: str) -> list[dict]:
    records = read_csv(path)
    if not records or name_column not in records[0]:
        raise ValueError(f'{label} export must contain {name_column!r}')
    header = records[0]
    name_index = header.index(name_column)
    currency_index = header.index(currency_column) if currency_column in header else None
    email_index = header.index('email') if 'email' in header else None
    phone_index = header.index('phone') if 'phone' in header else None
    result = []
    for record_number, row in enumerate(records[1:], 2):
        if not row or not any(value.strip() for value in row):
            continue
        name = row[name_index].strip()
        if not name:
            raise ValueError(f'Missing {label} name at record {record_number}')
        currency = ''
        if currency_index is not None and currency_index < len(row):
            currency = row[currency_index].strip().upper()
        currency = currency or TARGET_BASE_CURRENCY
        if not re.fullmatch(r'[A-Z]{3}', currency):
            raise ValueError(f'Invalid {label} currency at record {record_number}')
        email = row[email_index].strip() if email_index is not None and email_index < len(row) else ''
        phone = row[phone_index].strip() if phone_index is not None and phone_index < len(row) else ''
        result.append({'name': name, 'currency': currency,
                       'email': email or None, 'phone': phone or None})
    if len({party['name'] for party in result}) != len(result):
        raise ValueError(f'Duplicate {label} names')
    return result


def parse_bills(path: Path) -> dict[tuple[str, str], dict]:
    records = read_csv(path)
    if not records:
        raise ValueError('Bill-item export is empty')
    header = records[0]
    required = ('vendor', 'invoice_num', 'account', 'amount', 'bill_date', 'currency', 'taxes')
    for name in required:
        if name not in header:
            raise ValueError(f'Bill-item export must contain {name!r}')
    index = {name: header.index(name) for name in required}
    bills: dict[tuple[str, str], dict] = {}
    for record_number, row in enumerate(records[1:], 2):
        if not row or not any(value.strip() for value in row):
            continue
        key = (row[index['vendor']].strip(), row[index['invoice_num']].strip())
        bill = bills.setdefault(key, {'lines': [], 'taxes': set(),
                                      'currency': row[index['currency']].strip().upper(),
                                      'bill_date': row[index['bill_date']].strip()})
        bill['lines'].append({'account': row[index['account']].strip(),
                              'amount': money(row[index['amount']])})
        if row[index['taxes']].strip():
            bill['taxes'].add(row[index['taxes']].strip())
    return bills


def base36(value: int) -> str:
    result = ''
    while value:
        value, remainder = divmod(value, 36)
        result = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ'[remainder] + result
    return (result or '0').rjust(5, '0')


def reserve_numbers(cursor, company: str, year: int, count: int) -> list[str]:
    if not count:
        return []
    cursor.execute('insert into company_entity_number_sequences(company_id,entity_year,next_ordinal) '
                   'values (%s,%s,1) on conflict do nothing', (company, year))
    cursor.execute('update company_entity_number_sequences set next_ordinal=next_ordinal+%s '
                   'where company_id=%s and entity_year=%s returning next_ordinal-%s',
                   (count, company, year, count))
    first = cursor.fetchone()[0]
    if first + count > 36 ** 5:
        raise ValueError('Entity number sequence exhausted')
    return [f'EN{year}{base36(n)}' for n in range(first, first + count)]


def reserve_display_number(cursor, company: str, scope_key: str, prefix: str, padding: int) -> str:
    cursor.execute('insert into company_numbering_sequences(company_id, scope_key, prefix, next_number, padding) '
                   'values (%s,%s,%s,1,%s) on conflict (company_id, scope_key) do nothing',
                   (company, scope_key, prefix, padding))
    cursor.execute('update company_numbering_sequences set next_number = next_number + 1, updated_at = now() '
                   'where company_id=%s and scope_key=%s returning next_number - 1',
                   (company, scope_key))
    issued = cursor.fetchone()[0]
    return f'{prefix}{int(issued):0{padding}d}'


def file_info(path: Path) -> dict:
    return {'filename': path.name, 'bytes': path.stat().st_size,
            'sha256': hashlib.sha256(path.read_bytes()).hexdigest()}


def copy_rows(cursor, table: str, columns: list[str], rows: list[tuple]) -> None:
    if not rows:
        return
    # Both the table and columns come exclusively from constants in this tool.
    with cursor.copy(f'copy {table} ({",".join(columns)}) from stdin') as stream:
        for row in rows:
            stream.write_row(row)


def switch_base_currency(cursor, company: str, previous: str, target: str) -> dict:
    cursor.execute('select count(*) from company_currencies where company_id=%s and currency_code=%s',
                   (company, target))
    if cursor.fetchone()[0]:
        raise ValueError(f'Company already has a {target} currency row; review before switching')
    statements = [
        ('companies',
         'update companies set base_currency_code=%s, updated_at=now() where id=%s and base_currency_code=%s',
         (target, company, previous)),
        ('company_books',
         'update company_books set book_base_currency_code=%s, functional_currency_code=%s, '
         'presentation_currency_code=%s, updated_at=now() '
         'where company_id=%s and book_base_currency_code=%s',
         (target, target, target, company, previous)),
        ('accounts',
         'update accounts set currency_code=%s, updated_at=now() where company_id=%s and currency_code=%s',
         (target, company, previous)),
        ('company_chart_template_bindings',
         'update company_chart_template_bindings set base_currency_code=%s '
         'where company_id=%s and base_currency_code=%s',
         (target, company, previous)),
        ('company_currencies',
         'update company_currencies set currency_code=%s where company_id=%s and currency_code=%s',
         (target, company, previous)),
        ('company_settings',
         "update company_settings set currency = jsonb_set(currency, '{baseCurrencyCode}', to_jsonb(%s::text)), "
         "updated_at=now() where company_id=%s and currency->>'baseCurrencyCode'=%s",
         (target, company, previous)),
    ]
    affected = {}
    for table, statement, parameters in statements:
        cursor.execute(statement, parameters)
        affected[table] = cursor.rowcount
    for table in ('companies', 'company_books', 'company_chart_template_bindings',
                  'company_currencies', 'company_settings'):
        if affected[table] != 1:
            raise ValueError(f'Base currency switch affected {affected[table]} {table} rows')
    cursor.execute('select count(*) from accounts where company_id=%s and currency_code<>%s', (company, target))
    if cursor.fetchone()[0]:
        raise ValueError('Accounts still carry another currency after the switch')
    return {'previous': previous, 'current': target, 'accounts_updated': affected['accounts']}


def run_import(args, header: list[str], entries: list[dict], customers: list[dict],
               vendors: list[dict], bills: dict[tuple[str, str], dict]) -> dict:
    import psycopg
    from psycopg.types.json import Jsonb

    company = args.company
    manifest = {'journal': file_info(args.journal), 'customers': file_info(args.customers),
                'vendors': file_info(args.vendors), 'bills': file_info(args.bills),
                'journal_columns': header}
    manifest_hash = hashlib.sha256(json.dumps(manifest, sort_keys=True, ensure_ascii=False).encode()).hexdigest()
    batch_id = stable_id(company, 'batch', manifest_hash)
    connection = psycopg.connect(dbname=args.database)
    try:
        with connection.cursor() as cursor:
            cursor.execute("set local timezone to 'UTC'")
            cursor.execute('select pg_advisory_xact_lock(hashtext(%s))', (f'wave-je:{company}',))
            cursor.execute('select legal_name, base_currency_code, status from companies where id=%s for update',
                           (company,))
            row = cursor.fetchone()
            if not row or row[0] != args.expected_company:
                raise ValueError('Target company identity does not match the reviewed import')
            if row[2] != 'active':
                raise ValueError('Target company is not active')
            current_currency = row[1].strip()
            cursor.execute('select count(*) from journal_entries where company_id=%s', (company,))
            existing = cursor.fetchone()[0]
            if existing:
                cursor.execute('select count(*) from journal_entries where company_id=%s and posting_run_id=%s',
                               (company, batch_id))
                if cursor.fetchone()[0] == existing:
                    connection.rollback()
                    return {'status': 'already_imported', 'batch_id': str(batch_id)}
                raise ValueError('This first import expects an empty target GL; existing journals were left intact')
            for table in ('customers', 'vendors', 'invoices', 'bills'):
                cursor.execute(f'select count(*) from {table} where company_id=%s', (company,))
                if cursor.fetchone()[0]:
                    raise ValueError(f'Target company already has {table}; review before importing')

            switch = None
            if current_currency != TARGET_BASE_CURRENCY:
                if args.switch_base_currency_from != current_currency:
                    raise ValueError(
                        f'Target company base currency is {current_currency}; '
                        f'pass --switch-base-currency-from {current_currency} to move it to {TARGET_BASE_CURRENCY}')
                switch = switch_base_currency(cursor, company, current_currency, TARGET_BASE_CURRENCY)

            cursor.execute('select code, is_active from accounts where company_id=%s', (company,))
            chart = {code: active for code, active in cursor.fetchall()}
            new_codes = {code for code, _, _, _ in NEW_ACCOUNTS}
            for code in new_codes:
                if code in chart:
                    raise ValueError(f'Target account code {code} already exists')
            for wave_name, code in ACCOUNT_TARGETS.items():
                if code in new_codes:
                    continue
                if code not in chart:
                    raise ValueError(f'Missing target account {code} for {wave_name!r}')
                if not chart[code]:
                    raise ValueError(f'Target account {code} for {wave_name!r} is inactive')
            cursor.execute("select extract(year from (now() at time zone 'UTC'))::int")
            year = cursor.fetchone()[0]
            numbers = iter(reserve_numbers(cursor, company, year, len(NEW_ACCOUNTS)))
            for code, name, root, detail in NEW_ACCOUNTS:
                cursor.execute(
                    'insert into accounts(id, company_id, entity_number, code, name, root_type, detail_type, '
                    'is_active, is_system, is_system_default, currency_code, allow_manual_posting) '
                    'values (%s,%s,%s,%s,%s,%s,%s,true,false,false,%s,true)',
                    (stable_id(company, 'account', f'wave:{code}'), company, next(numbers),
                     code, name, root, detail, TARGET_BASE_CURRENCY))
            cursor.execute('select code, id from accounts where company_id=%s', (company,))
            account_ids = dict(cursor.fetchall())
            account_by_wave = {wave_name: account_ids[code] for wave_name, code in ACCOUNT_TARGETS.items()}
            for entry in entries:
                for line in entry['lines']:
                    if line['account_name'] not in account_by_wave:
                        raise ValueError(f'Unmapped ledger account: {line["account_name"]!r}')

            ledger_customers = {entry['party'] for entry in entries if entry['party_type'] == 'customer'}
            ledger_vendors = {entry['party'] for entry in entries if entry['party_type'] == 'vendor'}
            if ledger_customers != {party['name'] for party in customers}:
                raise ValueError('Customer export does not match the ledger counterparties')
            if ledger_vendors != {party['name'] for party in vendors}:
                raise ValueError('Vendor export does not match the ledger counterparties')
            ledger_bills = {(entry['party'], entry['bill_number'])
                            for entry in entries if entry['kind'] == 'bill'}
            if ledger_bills != set(bills):
                raise ValueError('Bill-item export does not match the ledger bills')
            for party in customers + vendors:
                if party['currency'] != TARGET_BASE_CURRENCY:
                    raise ValueError(f'Counterparty {party["name"]!r} uses a currency other than '
                                     f'{TARGET_BASE_CURRENCY}; multi-currency is not part of this import')

            numbers = iter(reserve_numbers(cursor, company, year, len(customers) + len(vendors)))
            party_numbers = {}
            for party in customers:
                number = reserve_display_number(cursor, company, 'customer-display', 'CUS-', 6)
                cursor.execute(
                    'insert into customers(id, company_id, entity_number, customer_number, display_name, '
                    'default_currency_code, email, phone, is_active, currency_locked) '
                    'values (%s,%s,%s,%s,%s,%s,%s,%s,true,false)',
                    (stable_id(company, 'customer', party['name']), company, next(numbers), number,
                     party['name'], party['currency'], party['email'], party['phone']))
                party_numbers[party['name']] = {'kind': 'customer', 'number': number}
            for party in vendors:
                number = reserve_display_number(cursor, company, 'vendor-display', 'VEN-', 6)
                cursor.execute(
                    'insert into vendors(id, company_id, entity_number, vendor_number, display_name, '
                    'default_currency_code, email, phone, is_active, currency_locked) '
                    'values (%s,%s,%s,%s,%s,%s,%s,%s,true,false)',
                    (stable_id(company, 'vendor', party['name']), company, next(numbers), number,
                     party['name'], party['currency'], party['email'], party['phone']))
                party_numbers[party['name']] = {'kind': 'vendor', 'number': number}

            by_year = collections.Counter(entry['date'].year for entry in entries)
            year_numbers = {year_: iter(reserve_numbers(cursor, company, year_, count))
                            for year_, count in by_year.items()}
            je_rows, line_rows, ledger_rows = [], [], []
            source_totals = collections.defaultdict(lambda: [ZERO, ZERO])
            source_lines = 0
            zero_lines = 0
            zero_journals = 0
            for entry in sorted(entries, key=lambda item: (item['date'], int(item['source_id']))):
                source_lines += len(entry['lines'])
                source_id = stable_id(company, 'source', entry['source_id'])
                je_id = stable_id(company, 'journal', entry['source_id'])
                posted_at = dt.datetime.combine(entry['date'], dt.time(), tzinfo=dt.timezone.utc)
                debit = sum((line['debit'] for line in entry['lines']), ZERO)
                credit = sum((line['credit'] for line in entry['lines']), ZERO)
                if debit == ZERO and credit == ZERO:
                    zero_journals += 1
                je_rows.append((je_id, company, next(year_numbers[entry['date'].year]),
                                f'WAVE-{entry["source_id"]}', 'posted',
                                f'wave_{entry["kind"]}', source_id,
                                TARGET_BASE_CURRENCY, TARGET_BASE_CURRENCY,
                                D(1), entry['date'], 'identity',
                                debit, credit, debit, credit, batch_id,
                                f'wave:journal:{entry["source_id"]}', posted_at, args.actor,
                                entry['source_id']))
                for line in entry['lines']:
                    if not (line['debit'] or line['credit']):
                        zero_lines += 1
                        continue
                    account_id = account_by_wave[line['account_name']]
                    line_id = stable_id(company, 'journal-line',
                                        f'{entry["source_id"]}:{line["position"]}')
                    ledger_rows.append((stable_id(company, 'ledger-line',
                                                  f'{entry["source_id"]}:{line["position"]}'),
                                        company, je_id, line_id, entry['date'], account_id,
                                        line['debit'], line['credit'], TARGET_BASE_CURRENCY,
                                        line['debit'], line['credit']))
                    line_rows.append((line_id, company, je_id, line['position'], account_id,
                                      line['description'], line['debit'], line['credit'],
                                      line['debit'], line['credit'],
                                      'historical_import', line['position'], entry['party'] or None))
                    source_totals[line['account_name']][0] += line['debit']
                    source_totals[line['account_name']][1] += line['credit']
            copy_rows(cursor, 'journal_entries',
                      ['id', 'company_id', 'entity_number', 'display_number', 'status', 'source_type',
                       'source_id', 'transaction_currency_code', 'base_currency_code', 'exchange_rate',
                       'exchange_rate_date', 'exchange_rate_source', 'total_tx_debit', 'total_tx_credit',
                       'total_debit', 'total_credit', 'posting_run_id', 'idempotency_key', 'posted_at',
                       'created_by_user_id', 'import_reference_number'], je_rows)
            copy_rows(cursor, 'journal_entry_lines',
                      ['id', 'company_id', 'journal_entry_id', 'line_number', 'account_id', 'description',
                       'tx_debit', 'tx_credit', 'debit', 'credit', 'posting_role', 'source_line_number',
                       'import_party_name'], line_rows)
            copy_rows(cursor, 'ledger_entries',
                      ['id', 'company_id', 'journal_entry_id', 'journal_entry_line_id', 'posting_date',
                       'account_id', 'debit', 'credit', 'transaction_currency_code', 'tx_debit', 'tx_credit'],
                      ledger_rows)

            cursor.execute('select count(*), coalesce(sum(total_debit),0), coalesce(sum(total_credit),0) '
                           'from journal_entries where company_id=%s and posting_run_id=%s',
                           (company, batch_id))
            count, debit_total, credit_total = cursor.fetchone()
            source_debit = sum((row[14] for row in je_rows), ZERO)
            source_credit = sum((row[15] for row in je_rows), ZERO)
            if (count, debit_total, credit_total) != (len(entries), source_debit, source_credit):
                raise ValueError('Journal header totals do not match source totals')
            cursor.execute('select journal_entry_id from journal_entry_lines where company_id=%s '
                           'group by journal_entry_id having sum(debit-credit)<>0 or sum(tx_debit-tx_credit)<>0',
                           (company,))
            if cursor.fetchall():
                raise ValueError('Stored journal lines do not balance in both currencies')
            cursor.execute('select account_id, sum(debit), sum(credit) from ledger_entries '
                           'where company_id=%s group by account_id', (company,))
            stored = {str(row[0]): [row[1], row[2]] for row in cursor.fetchall()}
            for wave_name, expected in source_totals.items():
                if stored.get(str(account_by_wave[wave_name])) != expected:
                    raise ValueError(f'Account ledger turnover differs from source: {wave_name}')
            cursor.execute('select coalesce(sum(debit - credit),0) from ledger_entries where company_id=%s',
                           (company,))
            if cursor.fetchone()[0] != ZERO:
                raise ValueError('Imported ledger is not in trial balance')
            cursor.execute('select count(*) from ledger_entries where company_id=%s', (company,))
            if cursor.fetchone()[0] != len(ledger_rows):
                raise ValueError('Unexpected ledger row count')

            verification = {
                'company_id': company,
                'batch_id': str(batch_id),
                'base_currency': TARGET_BASE_CURRENCY,
                'base_currency_switch': switch,
                'journals': count,
                'source_lines': source_lines,
                'posted_lines': len(ledger_rows),
                'zero_information_lines_preserved': zero_lines,
                'zero_amount_journals_preserved': zero_journals,
                'debit': str(debit_total),
                'credit': str(credit_total),
                'customers': len(customers),
                'vendors': len(vendors),
                'bills_provenanced': len(bills),
                'accounts_created': len(NEW_ACCOUNTS),
                'account_balances': {wave_name: str(totals[0] - totals[1])
                                     for wave_name, totals in sorted(source_totals.items())},
                'currencies': [TARGET_BASE_CURRENCY],
                'document_mode': 'GL and counterparty master data only; source bills/invoices/payments '
                                 'provenanced by the export files and deferred to a document phase',
            }
            if switch:
                cursor.execute('insert into audit_logs(company_id, actor_type, actor_id, entity_type, entity_id, '
                               'action, payload) values (%s,%s,%s,%s,%s,%s,%s)',
                               (company, 'business_user', args.actor, 'company', company,
                                'base_currency_changed',
                                Jsonb({'previous_currency': switch['previous'],
                                       'base_currency_code': switch['current'],
                                       'accounts_updated': switch['accounts_updated'],
                                       'reason': 'Wave ledger export is in the home currency and the '
                                                 'company had no postings'})))
            cursor.execute('insert into audit_logs(company_id, actor_type, actor_id, entity_type, entity_id, '
                           'action, payload) values (%s,%s,%s,%s,%s,%s,%s)',
                           (company, 'business_user', args.actor, 'wave_journal_import', str(batch_id),
                            'historical_journal_imported', Jsonb(verification)))
            cursor.execute('analyze accounts; analyze journal_entries; analyze journal_entry_lines; '
                           'analyze ledger_entries')
            if args.commit:
                connection.commit()
            else:
                connection.rollback()
            return {'status': 'committed' if args.commit else 'dry_run_rolled_back',
                    'batch_id': str(batch_id),
                    'manifest': manifest,
                    'verification': verification,
                    'party_numbers': party_numbers,
                    'account_mapping': [
                        {'wave_account': wave_name, 'target_code': code,
                         'account_id': str(account_by_wave[wave_name]),
                         'created': any(item[0] == code for item in NEW_ACCOUNTS)}
                        for wave_name, code in sorted(ACCOUNT_TARGETS.items())]}
    except Exception:
        connection.rollback()
        raise
    finally:
        connection.close()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--journal', type=Path, required=True)
    parser.add_argument('--customers', type=Path, required=True)
    parser.add_argument('--vendors', type=Path, required=True)
    parser.add_argument('--bills', type=Path, required=True)
    parser.add_argument('--company', required=True)
    parser.add_argument('--expected-company', required=True)
    parser.add_argument('--actor', required=True)
    parser.add_argument('--database', default='citus_accounting')
    parser.add_argument('--switch-base-currency-from', default=None)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--commit', action='store_true')
    args = parser.parse_args()
    header, entries = parse_ledger(args.journal)
    customers = parse_parties(args.customers, 'customer_name', 'customer_currency', 'customer')
    vendors = parse_parties(args.vendors, 'vendor_name', 'vendor_currency', 'vendor')
    bills = parse_bills(args.bills)
    result = run_import(args, header, entries, customers, vendors, bills)
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2, default=str), encoding='utf-8')
    print(json.dumps({key: value for key, value in result.items() if key != 'account_mapping'},
                     ensure_ascii=False, default=str), flush=True)


if __name__ == '__main__':
    main()

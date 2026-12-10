"""Import verified QuickBooks Journal CSVs into the native GL, atomically.

Default execution rolls the entire transaction back. --commit is the explicit
write switch. Run on the DB host as an administrative PostgreSQL OS account.
No business documents or settlement applications are created by this phase.
"""
from __future__ import annotations

import argparse
import collections
import csv
import datetime as dt
from decimal import Decimal, ROUND_HALF_UP
import hashlib
import json
from pathlib import Path
import re
import sys
import uuid

D = Decimal
ZERO = D(0)
NS = uuid.UUID('f64cd49a-22cd-4f1b-a024-e610bdc4f90e')
MIGRATION = '2026-12-06-quickbooks-journal-import.sql'
AR = {'115000', '115005', '115010'}
AP = {'220010', '220020', '220030', '220040'}
ROOT_TYPES = {
    'Bank': 'asset', 'Accounts receivable (A/R)': 'asset',
    'Other Current Assets': 'asset', 'Property, plant and equipment': 'asset',
    'Long-term Assets': 'asset', 'Accounts payable (A/P)': 'liability',
    'Credit Card': 'liability', 'Other Current Liabilities': 'liability',
    'Long-term Liabilities': 'liability', 'Equity': 'equity',
    'Income': 'revenue', 'Other Income': 'revenue',
    'Cost of Goods Sold': 'cost_of_sales', 'Expenses': 'expense',
    'Other Expense': 'expense',
}


def money(text: str) -> Decimal:
    value = text.strip().replace(',', '').replace('$', '')
    if not value:
        return ZERO
    if value.startswith('(') and value.endswith(')'):
        value = '-' + value[1:-1]
    return D(value)


def stable_id(company: str, kind: str, key: str) -> uuid.UUID:
    return uuid.uuid5(NS, f'{company}/{kind}/{key}')


def canonical_name(name: str) -> str:
    parts = []
    for part in name.split(':'):
        part = re.sub(r'^\s*\d+\s+', '', part)
        part = re.sub(r'\s*\(deleted\)\s*$', '', part, flags=re.I)
        parts.append(' '.join(part.split()).casefold())
    return ':'.join(parts)


def read_csv(path: Path) -> list[list[str]]:
    with path.open(encoding='utf-8-sig', newline='') as stream:
        return list(csv.reader(stream))


def detail_type(source_type: str, detail: str) -> str:
    if source_type == 'Bank':
        return 'bank'
    if source_type == 'Accounts receivable (A/R)':
        return 'accounts_receivable'
    if source_type == 'Accounts payable (A/P)':
        return 'accounts_payable'
    if source_type == 'Credit Card':
        return 'credit_card'
    direct = {
        'Accumulated Depreciation': 'contra_asset', 'Undeposited Funds': 'undeposited_funds',
        'Prepaid Expenses': 'prepaids', 'Inventory': 'inventory', 'Investments': 'short_term_investments',
        'Common Stock': 'capital_stock', 'Preferred Stock': 'capital_stock',
        'Opening Balance Equity': 'opening_balance', 'Retained Earnings': 'retained_earnings',
        'Exchange Gain or Loss': 'fx', 'GST/HST Payable': 'tax', 'GST/HST Suspense': 'tax',
        'Current Tax Liability': 'tax', 'Payroll Expenses': 'payroll',
        'Advertising/Promotional': 'advertising', 'Bad debts': 'bad_debt',
        'Bank charges': 'bank_fees', 'Dues and Subscriptions': 'other_expense',
        'Insurance': 'insurance', 'Interest paid': 'interest',
        'Legal and professional fees': 'professional_fees', 'Meals and entertainment': 'meals',
        'Rent or Lease of Buildings': 'rent', 'Taxes Paid': 'taxes_licenses',
        'Travel': 'travel', 'Utilities': 'utilities',
    }
    if detail in direct:
        return direct[detail]
    root = ROOT_TYPES[source_type]
    if root == 'asset':
        return 'fixed_asset' if source_type == 'Property, plant and equipment' else 'other_asset'
    if root == 'liability':
        return 'long_term_debt' if source_type == 'Long-term Liabilities' else 'other_liability'
    if root == 'equity':
        return 'capital_stock'
    if root == 'revenue':
        return 'other_income' if source_type == 'Other Income' else 'service_revenue'
    return 'cogs' if root == 'cost_of_sales' else 'other_expense'


def parse_journal(path: Path) -> tuple[list[str], list[dict]]:
    records = read_csv(path)
    header = records[4]
    required = {1: 'Transaction date', 6: 'Distribution account number',
                10: 'Line currency', 22: 'Foreign debit', 23: 'Foreign credit'}
    for index, name in required.items():
        if len(header) <= index or header[index] != name:
            raise ValueError(f'Journal column {index} must be {name!r}')
    entries = []
    current = None
    for record_number, row in enumerate(records[5:], 6):
        if not row or not any(row):
            continue
        if row[0].strip().isdigit():
            current = {'source_id': row[0].strip(), 'lines': []}
            entries.append(current)
        elif row[1].strip():
            if current is None:
                raise ValueError('Posting row without a transaction group')
            if len(row) != len(header):
                raise ValueError(f'Incorrect field count at record {record_number}')
            values = [money(row[i]) for i in (8, 9, 22, 23)]
            if any(x < 0 for x in values) or (values[0] and values[1]) or (values[2] and values[3]):
                raise ValueError(f'Invalid debit/credit sides at record {record_number}')
            current['lines'].append({'record_number': record_number, 'row': row,
                                     'debit': values[0], 'credit': values[1],
                                     'tx_debit': values[2], 'tx_credit': values[3]})
    if len({e['source_id'] for e in entries}) != len(entries):
        raise ValueError('Duplicate source transaction groups')
    for entry in entries:
        rows = entry['lines']
        if not rows:
            raise ValueError(f'Empty group {entry["source_id"]}')
        first = rows[0]['row']
        if any((x['row'][1], x['row'][2], x['row'][3]) != (first[1], first[2], first[3]) for x in rows):
            raise ValueError('A source group contains different document identities')
        entry.update(date=dt.datetime.strptime(first[1], '%d/%m/%Y').date(),
                     original_type=first[2], number=first[3], party=first[4])
        currencies = {x['row'][10] for x in rows if x['tx_debit'] or x['tx_credit']}
        if len(currencies) > 1:
            raise ValueError(f'Group {entry["source_id"]} has multiple nonzero native currencies')
        entry['currency'] = next(iter(currencies)) if currencies else (first[10] or 'CAD')
        for left, right in [('debit', 'credit'), ('tx_debit', 'tx_credit')]:
            if sum((x[left] - x[right] for x in rows), ZERO) != 0:
                raise ValueError(f'Unbalanced {left} in group {entry["source_id"]}')
        rate = D(1)
        rate_source = 'identity'
        if entry['currency'] != 'CAD':
            rate_source = 'quickbooks_reported_rounded'
            rate = money(first[24]) or D(1)
            for line in rows:
                native = line['tx_debit'] or line['tx_credit']
                base = line['debit'] or line['credit']
                if native and base:
                    rate = (base / native).quantize(D('.0000000001'), rounding=ROUND_HALF_UP)
                    rate_source = 'quickbooks_posted_amount_ratio'
                    break
        entry.update(rate=rate, rate_source=rate_source)
        entry['fingerprint'] = hashlib.sha256(json.dumps(
            [x['row'] for x in rows], ensure_ascii=False, separators=(',', ':')).encode()).hexdigest()
    return header, entries


def prepare_accounts(path: Path, entries: list[dict]) -> list[dict]:
    result = []
    for row in read_csv(path)[4:]:
        if not row or not row[1] or not row[2]:
            continue
        if row[2] not in ROOT_TYPES:
            raise ValueError(f'Unknown account type: {row[2]}')
        result.append({'key': f'code:{row[0]}' if row[0] else f'name:{canonical_name(row[1])}',
                       'source_code': row[0], 'code': row[0], 'full_name': row[1],
                       'source_type': row[2], 'source_detail': row[3], 'currency': row[6] or 'CAD',
                       'is_historical': False, 'source_record': row,
                       'reported_balance': None if not row[5] else money(row[5])})
    bycode = {a['source_code']: a for a in result if a['source_code']}
    byname = {canonical_name(a['full_name']): a for a in result}
    if len(byname) != len(result):
        raise ValueError('Ambiguous account full names')
    # Historical deleted accounts and their absent parent accounts remain part
    # of the original ledger even when omitted from the current account list.
    for entry in entries:
        for line in entry['lines']:
            row = line['row']
            if not row[6] or row[6] in bycode:
                continue
            source_type = row[36]
            if source_type not in ROOT_TYPES:
                raise ValueError(f'Unknown historical account type {source_type}')
            parts = row[7].split(':')
            for index, part in enumerate(parts):
                match = re.match(r'\s*(\d+)\s+(.+)', part)
                if not match:
                    raise ValueError(f'Cannot recover historical account identity: {row[7]}')
                code = match[1]
                full_name = ':'.join(re.sub(r'^\s*\d+\s+', '', p) for p in parts[:index + 1])
                if code in bycode:
                    continue
                currency = 'CAD'
                # These are account-name declarations, not transaction-currency
                # guesses. The source name is retained for later reconciliation.
                for candidate in ['USD', 'CAD', 'EUR', 'GBP', 'CNY']:
                    if re.search(r'\b' + candidate + r'\b', row[7], re.I):
                        currency = candidate
                        break
                account = {'key': f'code:{code}', 'source_code': code, 'code': code,
                           'full_name': full_name, 'source_type': source_type,
                           'source_detail': '', 'currency': currency, 'is_historical': True,
                           'source_record': {'journal_account_name': row[7],
                                             'currency_basis': 'historical_account_name'},
                           'reported_balance': None}
                result.append(account)
                bycode[code] = account
                byname[canonical_name(full_name)] = account
    used = {a['code'] for a in result if a['code']}
    next_code = 980001
    for account in result:
        if not account['code']:
            while str(next_code) in used:
                next_code += 1
            account['code'] = str(next_code)
            used.add(str(next_code))
            next_code += 1
        if len(account['code']) != 6 or not account['code'].isdigit():
            raise ValueError(f'Expected six-digit account code: {account["code"]}')
        account['root'] = ROOT_TYPES[account['source_type']]
        account['detail'] = detail_type(account['source_type'], account['source_detail'])
        account['name'] = re.sub(r'\s*\(deleted\)\s*$', '', account['full_name'].split(':')[-1], flags=re.I).strip()
        account['parent_key'] = None
        if ':' in account['full_name']:
            parent = byname.get(canonical_name(account['full_name'].rsplit(':', 1)[0]))
            if parent is None:
                raise ValueError(f'Missing account parent: {account["full_name"]}')
            account['parent_key'] = parent['key']
    for entry in entries:
        for line in entry['lines']:
            row = line['row']
            account = bycode.get(row[6]) if row[6] else byname.get(canonical_name(row[7]))
            financial = any(line[k] for k in ('debit', 'credit', 'tx_debit', 'tx_credit'))
            if account is None and financial:
                raise ValueError(f'Unmapped posting account: {row[6]} {row[7]}')
            line['account_key'] = None if account is None else account['key']
    return result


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


def run_import(args, header: list[str], entries: list[dict], source_accounts: list[dict]) -> dict:
    import psycopg
    from psycopg.types.json import Jsonb
    company = args.company
    manifest = {'journal': file_info(args.journal), 'accounts': file_info(args.accounts), 'journal_columns': header}
    batch_id = stable_id(company, 'batch', manifest['journal']['sha256'] + manifest['accounts']['sha256'])
    connection = psycopg.connect(dbname=args.database)
    try:
        with connection.cursor() as cursor:
            cursor.execute("set local timezone to 'UTC'")
            cursor.execute('select pg_advisory_xact_lock(hashtext(%s))', (f'quickbooks-je:{company}',))
            cursor.execute(args.migration.read_text(encoding='utf-8-sig'))
            cursor.execute('select verification from quickbooks_journal_import_batches where company_id=%s and id=%s', (company, batch_id))
            previous = cursor.fetchone()
            if previous:
                connection.rollback()
                return {'status': 'already_imported', 'batch_id': str(batch_id), 'verification': previous[0]}
            cursor.execute('lock table accounts,journal_entries,journal_entry_lines,ledger_entries in share row exclusive mode')
            cursor.execute('select legal_name,base_currency_code,account_code_length,multi_currency_enabled '
                           'from companies where id=%s for update', (company,))
            row = cursor.fetchone()
            if not row or row[0] != args.expected_company or row[1].strip() != 'CAD':
                raise ValueError('Target company identity/base currency does not match the reviewed import')
            previous_company = dict(zip(['legal_name','base_currency_code','account_code_length','multi_currency_enabled'], row))
            cursor.execute('select count(*) from journal_entries where company_id=%s', (company,))
            if cursor.fetchone()[0]:
                raise ValueError('This first import expects an empty target GL; existing journals were left intact')
            cursor.execute('select is_owner from company_memberships where company_id=%s and user_id=%s and is_active', (company,args.actor))
            if cursor.fetchone() != (True,):
                raise ValueError('The recorded import actor must be the active company owner')
            cursor.execute('select row_to_json(a) from accounts a where company_id=%s order by code', (company,))
            old_accounts = [r[0] for r in cursor.fetchall()]
            if any(a['code'].isdigit() and len(a['code']) == 6 for a in old_accounts):
                raise ValueError('Target already has custom six-digit accounts; review before merging its chart')
            # Retain original account IDs used by platform control mappings.
            role_targets = {'control_account:accounts_receivable:base': '115000',
                            'control_account:accounts_payable:base': '220010',
                            'cash:undeposited_funds': '117005', 'tax:payable': '230010',
                            'equity:opening_balance': '310000', 'equity:retained_earnings': '313000',
                            'fx:realized_gain': '650095'}
            bycode = {a['code']: a for a in source_accounts}
            byname = {canonical_name(a['full_name']): a for a in source_accounts}
            for key, name in [('inventory:asset','Inventory Asset'),('inventory:cogs','Cost of Goods Sold')]:
                found = byname.get(canonical_name(name))
                if found:
                    role_targets[key] = found['code']
            reused = set()
            for index, account in enumerate(old_accounts, 1):
                reserved = str(990000 + index)
                if reserved in bycode:
                    raise ValueError('Reserved template account code collides with the source chart')
                keep_active = bool(account['is_system'] or account['system_key'])
                cursor.execute('update accounts set code=%s,is_active=%s,updated_at=now() where id=%s and company_id=%s',
                               (reserved, keep_active, account['id'], company))
                target = role_targets.get(account['system_key'])
                if target:
                    if target not in bycode:
                        raise ValueError(f'Missing source control account: {target}')
                    mapped = bycode[target]
                    mapped['id'] = uuid.UUID(account['id'])
                    mapped['entity_number'] = account['entity_number']
                    mapped['system_key'] = account['system_key']
                    mapped['system_role'] = account['system_role']
                    mapped['is_system'] = account['is_system']
                    reused.add(mapped['key'])
            new_accounts = [a for a in source_accounts if a['key'] not in reused]
            numbers = iter(reserve_numbers(cursor, company, 2026, len(new_accounts)))
            for a in source_accounts:
                if a['key'] not in reused:
                    a['id'] = stable_id(company, 'account', a['key'])
                    a['entity_number'] = next(numbers)
                    a['system_key'] = None
                    a['system_role'] = None
                    a['is_system'] = False
                    if a['source_code'] in (AR | AP) and a['source_code'] not in {'115005'}:
                        role = 'accounts_receivable' if a['source_code'] in AR else 'accounts_payable'
                        a['system_key'] = f'control_account:{role}:{a["currency"]}'
                        a['system_role'] = role
                        a['is_system'] = True
            for a in source_accounts:
                manual = a['detail'] not in ('accounts_receivable','accounts_payable','retained_earnings')
                values = (a['code'],a['name'],a['root'],a['detail'],not a['is_historical'],a['is_system'],
                          a['key'] in reused,a['system_key'],a['system_role'],a['currency'],manual)
                if a['key'] in reused:
                    cursor.execute('update accounts set code=%s,name=%s,root_type=%s,detail_type=%s,is_active=%s,is_system=%s,'
                                   'is_system_default=%s,system_key=%s,system_role=%s,currency_code=%s,allow_manual_posting=%s,'
                                   'updated_at=now() where id=%s and company_id=%s', values+(a['id'],company))
                else:
                    cursor.execute('insert into accounts(id,company_id,entity_number,code,name,root_type,detail_type,is_active,'
                                   'is_system,is_system_default,system_key,system_role,currency_code,allow_manual_posting) '
                                   'values (%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s)',
                                   (a['id'],company,a['entity_number'])+values)
            accounts = {a['key']: a for a in source_accounts}
            for a in source_accounts:
                if a['parent_key']:
                    cursor.execute('update accounts set parent_account_id=%s where id=%s and company_id=%s',
                                   (accounts[a['parent_key']]['id'],a['id'],company))
            currencies = sorted({'CAD'} | {e['currency'] for e in entries} | {a['currency'] for a in source_accounts})
            for currency in currencies:
                cursor.execute('insert into company_currencies(company_id,currency_code,is_enabled) values (%s,%s,true) '
                               'on conflict(company_id,currency_code) do update set is_enabled=true', (company,currency))
            cursor.execute('update companies set account_code_length=6,multi_currency_enabled=true,updated_at=now() where id=%s', (company,))
            cursor.execute('update company_chart_template_bindings set account_code_length=6 where company_id=%s', (company,))
            previous_configuration = {'company': previous_company, 'accounts': old_accounts}
            cursor.execute('insert into quickbooks_journal_import_batches '
                           '(id,company_id,source_manifest,previous_configuration,verification,created_by_user_id) '
                           'values (%s,%s,%s,%s,%s,%s)',
                           (batch_id,company,Jsonb(manifest),Jsonb(previous_configuration),Jsonb({}),args.actor))
            copy_rows(cursor,'quickbooks_journal_import_accounts',
                      ['company_id','source_key','batch_id','account_id','source_code','source_full_name','source_record'],
                      [(company,a['key'],batch_id,a['id'],a['source_code'] or None,a['full_name'],Jsonb(a['source_record'])) for a in source_accounts])
            byyear = collections.Counter(e['date'].year for e in entries)
            year_numbers = {year: iter(reserve_numbers(cursor,company,year,count)) for year,count in byyear.items()}
            je_rows = []
            line_rows = []
            ledger_rows = []
            document_rows = []
            account_totals = collections.defaultdict(lambda: [ZERO,ZERO,ZERO,ZERO])
            source_lines = 0
            zero_information_lines = 0
            for entry in sorted(entries,key=lambda e:(e['date'],int(e['source_id']))):
                source_lines += len(entry['lines'])
                je_id = stable_id(company,'journal',entry['source_id'])
                source_id = stable_id(company,'source',entry['source_id'])
                source_type = 'quickbooks_' + re.sub(r'[^a-z0-9]+','_',entry['original_type'].lower()).strip('_')
                posted_at = dt.datetime.combine(entry['date'],dt.time(),tzinfo=dt.timezone.utc)
                td,tc,bd,bc = [sum((line[k] for line in entry['lines']),ZERO) for k in ('tx_debit','tx_credit','debit','credit')]
                je_rows.append((je_id,company,next(year_numbers[entry['date'].year]),f'QBO-{entry["source_id"]}','posted',
                                source_type,source_id,entry['currency'],'CAD',entry['rate'],entry['date'],entry['rate_source'],
                                td,tc,bd,bc,batch_id,f'quickbooks:journal:{entry["source_id"]}',posted_at,args.actor,entry['number'] or None))
                document_rows.append((company,entry['source_id'],batch_id,source_id,je_id,entry['original_type'],entry['number'] or None,
                                      entry['party'] or None,entry['date'],entry['currency'],entry['fingerprint'],
                                      Jsonb([{'record_number':line['record_number'],'fields':line['row']} for line in entry['lines']])))
                for number,line in enumerate(entry['lines'],1):
                    if not any(line[k] for k in ('debit','credit','tx_debit','tx_credit')):
                        zero_information_lines += 1
                        continue
                    a = accounts[line['account_key']]
                    line_id = stable_id(company,'journal-line',f'{entry["source_id"]}:{number}')
                    amounts = (line['tx_debit'],line['tx_credit'],line['debit'],line['credit'])
                    posting_role = 'historical_fx' if (line['debit'] or line['credit']) and not (line['tx_debit'] or line['tx_credit']) else 'historical_import'
                    line_rows.append((line_id,company,je_id,number,a['id'],line['row'][5] or None,*amounts,
                                      posting_role,number,line['row'][4] or ''))
                    ledger_rows.append((stable_id(company,'ledger-line',f'{entry["source_id"]}:{number}'),company,je_id,line_id,
                                        entry['date'],a['id'],line['debit'],line['credit'],entry['currency'],line['tx_debit'],line['tx_credit']))
                    for i,value in enumerate(amounts):
                        account_totals[a['key']][i] += value
            copy_rows(cursor,'journal_entries',
                      ['id','company_id','entity_number','display_number','status','source_type','source_id','transaction_currency_code',
                       'base_currency_code','exchange_rate','exchange_rate_date','exchange_rate_source','total_tx_debit','total_tx_credit',
                       'total_debit','total_credit','posting_run_id','idempotency_key','posted_at','created_by_user_id','import_reference_number'],je_rows)
            copy_rows(cursor,'journal_entry_lines',
                      ['id','company_id','journal_entry_id','line_number','account_id','description','tx_debit','tx_credit','debit','credit',
                       'posting_role','source_line_number','import_party_name'],line_rows)
            copy_rows(cursor,'ledger_entries',
                      ['id','company_id','journal_entry_id','journal_entry_line_id','posting_date','account_id','debit','credit',
                       'transaction_currency_code','tx_debit','tx_credit'],ledger_rows)
            copy_rows(cursor,'quickbooks_journal_import_documents',
                      ['company_id','source_transaction_id','batch_id','source_id','journal_entry_id','source_transaction_type','source_number',
                       'source_party_name','posting_date','currency_code','source_fingerprint','source_rows'],document_rows)
            cursor.execute('select count(*),coalesce(sum(total_debit),0),coalesce(sum(total_credit),0) from journal_entries '
                           'where company_id=%s and posting_run_id=%s', (company,batch_id))
            count,debit,credit = cursor.fetchone()
            source_debit=sum((e[14] for e in je_rows),ZERO)
            source_credit=sum((e[15] for e in je_rows),ZERO)
            if (count,debit,credit)!=(len(entries),source_debit,source_credit):
                raise ValueError('Journal header totals do not match source totals')
            cursor.execute('select journal_entry_id,coalesce(sum(debit-credit),0),coalesce(sum(tx_debit-tx_credit),0) '
                           'from journal_entry_lines where company_id=%s group by journal_entry_id '
                           'having sum(debit-credit)<>0 or sum(tx_debit-tx_credit)<>0', (company,))
            if cursor.fetchall():
                raise ValueError('Stored journal lines do not balance in both currencies')
            cursor.execute('select account_id,sum(tx_debit),sum(tx_credit),sum(debit),sum(credit) from ledger_entries '
                           'where company_id=%s group by account_id', (company,))
            stored = {str(r[0]):list(r[1:]) for r in cursor.fetchall()}
            for key,expected in account_totals.items():
                if stored.get(str(accounts[key]['id'])) != expected:
                    raise ValueError(f'Account ledger turnover differs from source: {accounts[key]["code"]}')
            balance_checks=[]
            for a in source_accounts:
                if a['reported_balance'] is None:
                    continue
                direct=account_totals[a['key']][2]-account_totals[a['key']][3]
                prefix=canonical_name(a['full_name'])+':'
                rolled=direct+sum((account_totals[b['key']][2]-account_totals[b['key']][3] for b in source_accounts
                                   if canonical_name(b['full_name']).startswith(prefix)),ZERO)
                if a['reported_balance'] not in (direct,rolled):
                    raise ValueError(f'Source chart balance mismatch: {a["code"]}')
                balance_checks.append(a['code'])
            cursor.execute('select count(*) from ledger_entries where company_id=%s', (company,))
            if cursor.fetchone()[0] != len(ledger_rows):
                raise ValueError('Unexpected ledger row count')
            verification={'company_id':company,'batch_id':str(batch_id),'journals':count,'source_lines':source_lines,
                          'posted_lines':len(ledger_rows),'zero_information_lines_preserved':zero_information_lines,
                          'zero_amount_journals_preserved':sum(e[14]==0 and e[15]==0 for e in je_rows),
                          'debit_CAD':str(debit),'credit_CAD':str(credit),
                          'source_accounts_mapped':len(source_accounts),'new_accounts':len(new_accounts),'control_ids_reused':len(reused),
                          'source_account_balances_checked':len(balance_checks),
                          'currencies':currencies,'document_mode':'GL first; source business documents and settlements remain deferred'}
            cursor.execute('update quickbooks_journal_import_batches set verification=%s where id=%s and company_id=%s',
                           (Jsonb(verification),batch_id,company))
            cursor.execute('insert into audit_logs(company_id,actor_type,actor_id,entity_type,entity_id,action,payload) '
                           'values (%s,%s,%s,%s,%s,%s,%s)',
                           (company,'business_user',args.actor,'quickbooks_journal_import',str(batch_id),'historical_journal_imported',Jsonb(verification)))
            cursor.execute('insert into schema_migrations(name) values(%s) on conflict do nothing', (MIGRATION,))
            cursor.execute('analyze accounts; analyze journal_entries; analyze journal_entry_lines; analyze ledger_entries')
            if args.commit:
                connection.commit()
            else:
                connection.rollback()
            return {'status':'committed' if args.commit else 'dry_run_rolled_back','verification':verification,
                    'account_mapping':[{'source_code':a['source_code'],'source_name':a['full_name'],'target_code':a['code'],
                                       'account_id':str(a['id']),'historical':a['is_historical']} for a in source_accounts]}
    except Exception:
        connection.rollback()
        raise
    finally:
        connection.close()


def main() -> None:
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--journal',type=Path,required=True)
    parser.add_argument('--accounts',type=Path,required=True)
    parser.add_argument('--company',required=True)
    parser.add_argument('--expected-company',required=True)
    parser.add_argument('--actor',required=True)
    parser.add_argument('--database',default='citus_accounting')
    parser.add_argument('--migration',type=Path,required=True)
    parser.add_argument('--output',type=Path,required=True)
    parser.add_argument('--commit',action='store_true')
    args=parser.parse_args()
    header,entries=parse_journal(args.journal)
    accounts=prepare_accounts(args.accounts,entries)
    result=run_import(args,header,entries,accounts)
    args.output.write_text(json.dumps(result,ensure_ascii=False,indent=2,default=str),encoding='utf-8')
    print(json.dumps({k:v for k,v in result.items() if k!='account_mapping'},ensure_ascii=False,default=str),flush=True)


if __name__=='__main__':
    main()

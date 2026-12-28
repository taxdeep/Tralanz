using Citus.Accounting.Infrastructure.Persistence;
using Infrastructure.PostgreSQL;
using Infrastructure.PostgreSQL.Inventory;
using Npgsql;

namespace Citus.Accounting.IntegrationTests;

/// <summary>
/// Minimal runtime-schema bootstrap for isolated per-test schemas.
///
/// Production installs these objects through deploy/migrations and the
/// first-company provisioning path. The integration tests in this project
/// intentionally create a fresh schema per test with only the tables under
/// test, so product guards that check for deployment-installed schema fail
/// with "schema has not been installed" / "relation does not exist" unless
/// the fixture supplies the same baseline objects.
///
/// All statements are idempotent and scoped to the supplied connection
/// string's search_path (the isolated test schema). Existing tables created
/// by a test fixture are never replaced.
/// </summary>
internal static class IntegrationRuntimeFixtureSchema
{
    /// <summary>
    /// Ensures every entity-number document table scanned by
    /// PostgresSourceDocumentDraftNumbering.FindEntitySeedNumberAsync exists.
    /// Tables already installed by the test's own fixture are left untouched;
    /// only missing ones receive a minimal (company_id, entity_number) stub.
    /// </summary>
    public static async Task EnsureEntitySeedScannerTablesAsync(
        string connectionString,
        bool excludeBills = false,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var billsEntry = excludeBills ? "" : "'bills',\n                ";
        command.CommandText =
            $$"""
            do $$
            declare
              t text;
            begin
              foreach t in array array[
                'manual_journal_documents',
                'journal_entries',
                'invoices',
                {{billsEntry}}'credit_notes',
                'vendor_credits',
                'receive_payments',
                'pay_bills',
                'credit_applications',
                'vendor_credit_applications',
                'fx_revaluation_batches',
                'sales_receipts',
                'refund_receipts',
                'bank_transfers',
                'bank_deposits',
                'tax_returns'
              ] loop
                if to_regclass(t) is null then
                  execute format(
                    'create table %I ('
                    || 'id uuid primary key default gen_random_uuid(), '
                    || 'company_id char(7) not null, '
                    || 'entity_number char(11) not null, '
                    || 'display_number text not null default '''', '
                    || 'status text not null default ''draft'')', t);
                end if;
              end loop;
            end $$;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using var sequenceCommand = connection.CreateCommand();
        sequenceCommand.CommandText =
            """
            create table if not exists company_entity_number_sequences (
              company_id char(7) not null,
              entity_year integer not null,
              next_ordinal bigint not null,
              primary key (company_id, entity_year)
            );

            create table if not exists company_numbering_sequences (
              company_id char(7) not null,
              scope_key text not null,
              prefix text not null,
              next_number bigint not null,
              padding smallint not null,
              suggestion_enabled boolean not null default true,
              updated_at timestamptz not null default now(),
              primary key (company_id, scope_key)
            );
            """;
        await sequenceCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Objects required by the GR/IR clearing policy guard and the inventory
    /// foundation guard. The 13 inventory core tables are created by the
    /// product's own PostgreSqlInventoryFoundationStore.EnsureSchemaAsync so
    /// the fixture cannot drift from production DDL.
    /// </summary>
    public static async Task EnsureInventoryRuntimeBootstrapAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                create table if not exists receipt_grir_clearing_account_policies (
                  company_id char(7) primary key references companies(id) on delete cascade,
                  grir_clearing_account_id uuid not null references accounts(id),
                  updated_by_user_id char(7) not null,
                  updated_at timestamptz not null default now()
                );

                -- Inventory module activation columns installed by first-company
                -- provisioning at deploy time; the isolated fixture's companies
                -- table is created without them.
                alter table companies add column if not exists inventory_module_enabled boolean not null default false;
                alter table companies add column if not exists inventory_module_enabled_at timestamptz null;
                alter table companies add column if not exists inventory_module_locked_at timestamptz null;
                alter table companies add column if not exists inventory_profile_tag text null;

                -- Stub only: inventory foundation DDL declares FKs to tax_codes(id).
                create table if not exists tax_codes (
                  id uuid primary key default gen_random_uuid()
                );

                -- Minimal primary-book governance probes used by the posting engine.
                create table if not exists company_books (
                  id uuid primary key default gen_random_uuid(),
                  company_id char(7) not null,
                  is_active boolean not null default true,
                  is_primary boolean not null default true,
                  effective_from date not null default '1900-01-01'
                );

                create table if not exists company_book_governance_signals (
                  id uuid primary key default gen_random_uuid(),
                  company_id char(7) not null,
                  company_book_id uuid not null,
                  signal_type text not null,
                  signal_date date not null,
                  reference_label text null,
                  created_at timestamptz not null default now()
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var connections = new PostgreSqlConnectionFactory(connectionString);
        var foundation = new PostgreSqlInventoryFoundationStore(connections);
        var accessor = new InventoryReceiptExecutionContextAccessor();

        await foundation.EnsureSchemaAsync(cancellationToken);
        await new PostgreSqlReceiptInventoryActivationStore(connections, foundation, accessor)
            .EnsureSchemaAsync(cancellationToken);
        await new PostgreSqlReceiptInventoryValuationStore(connections, foundation, accessor)
            .EnsureSchemaAsync(cancellationToken);
        await new PostgreSqlReceiptInventoryCostLayerEmissionStore(connections, foundation, accessor)
            .EnsureSchemaAsync(cancellationToken);
        await new PostgreSqlReceiptGrIrBridgeStore(connections, foundation)
            .EnsureSchemaAsync(cancellationToken);
    }

    /// <summary>
    /// GR/IR AP settlement lane. Must be called after bills, ap_open_items,
    /// journal_entries and the GR/IR bridge line are present. This store caches
    /// a process-wide static _schemaEnsured flag; reset it so each isolated
    /// test schema receives the authoritative DDL.
    /// </summary>
    public static async Task EnsureGrIrSettlementSchemaAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        var settlementStore = new PostgresReceiptGrIrApSettlementControlStore(
            new PostgresConnectionFactory(connectionString),
            new PostgresExecutionContextAccessor());
        typeof(PostgresReceiptGrIrApSettlementControlStore)
            .GetField("_schemaEnsured", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(null, false);
        await settlementStore.EnsureSchemaAsync(cancellationToken);
    }

    /// <summary>
    /// GR/IR posting batch tables. Installed directly rather than via the
    /// repository's EnsureSchemaAsync because that helper caches a process-wide
    /// static _schemaEnsured flag, which is invalid across isolated test schemas.
    /// Must be called after the full posting foundation and the GR/IR bridge lane
    /// are installed.
    /// </summary>
    public static async Task EnsureGrIrPostingSchemaAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            alter table receipt_grir_bridge_lines
              add column if not exists journal_entry_id uuid null references journal_entries(id) on delete set null;
            alter table receipt_grir_bridge_lines
              add column if not exists journal_entry_display_number text null;
            alter table receipt_grir_bridge_lines
              add column if not exists posted_by_user_id char(7) null;
            alter table receipt_grir_bridge_lines
              add column if not exists posted_at timestamptz null;

            create table if not exists receipt_grir_bridge_posting_batches (
              id uuid primary key,
              company_id char(7) not null references companies(id) on delete cascade,
              receipt_id uuid not null,
              entity_number char(11) not null,
              display_number text not null,
              status text not null,
              document_date date not null,
              transaction_currency_code char(3) not null,
              base_currency_code char(3) not null,
              grir_clearing_account_id uuid not null references accounts(id),
              total_amount_base numeric(20, 6) not null,
              line_count integer not null,
              journal_entry_id uuid null references journal_entries(id) on delete set null,
              journal_entry_display_number text null,
              created_by_user_id char(7) not null,
              created_at timestamptz not null default now(),
              posted_by_user_id char(7) null,
              posted_at timestamptz null,
              updated_at timestamptz not null default now()
            );

            create unique index if not exists ux_receipt_grir_bridge_posting_batches_entity
              on receipt_grir_bridge_posting_batches (company_id, entity_number);
            create index if not exists ix_receipt_grir_bridge_posting_batches_receipt
              on receipt_grir_bridge_posting_batches (company_id, receipt_id, created_at desc);

            create table if not exists receipt_grir_bridge_posting_batch_lines (
              id uuid primary key default gen_random_uuid(),
              company_id char(7) not null references companies(id) on delete cascade,
              posting_batch_id uuid not null references receipt_grir_bridge_posting_batches(id) on delete cascade,
              bridge_line_id uuid not null references receipt_grir_bridge_lines(id) on delete cascade,
              inventory_asset_account_id uuid not null references accounts(id),
              amount_base numeric(20, 6) not null,
              created_at timestamptz not null default now()
            );

            create unique index if not exists ux_receipt_grir_bridge_posting_batch_lines_bridge
              on receipt_grir_bridge_posting_batch_lines (company_id, bridge_line_id);
            create index if not exists ix_receipt_grir_bridge_posting_batch_lines_batch
              on receipt_grir_bridge_posting_batch_lines (company_id, posting_batch_id);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Full purchase-order document schema, installed directly because
    /// PostgresPurchaseOrderDocumentRepository.EnsureSchemaAsync uses a
    /// process-wide static _schemaEnsured flag and a 'public'-hardcoded probe.
    /// </summary>
    public static async Task EnsurePurchaseOrderSchemaAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            create table if not exists purchase_orders (
              id uuid primary key,
              company_id char(7) not null,
              entity_number char(11) not null,
              purchase_order_number text not null,
              vendor_id uuid not null,
              status text not null,
              order_date date not null,
              expected_date date null,
              vendor_reference text null,
              memo text null,
              created_by_user_id char(7) not null,
              created_at timestamptz not null default now(),
              updated_by_user_id char(7) null,
              updated_at timestamptz not null default now(),
              approved_by_user_id char(7) null,
              approved_at timestamptz null,
              issued_by_user_id char(7) null,
              issued_at timestamptz null,
              closed_by_user_id char(7) null,
              closed_at timestamptz null,
              cancelled_by_user_id char(7) null,
              cancelled_at timestamptz null,
              amendment_started_by_user_id char(7) null,
              amendment_started_at timestamptz null
            );

            create unique index if not exists ux_purchase_orders_company_entity_number
              on purchase_orders (company_id, entity_number);
            create unique index if not exists ux_purchase_orders_company_purchase_order_number
              on purchase_orders (company_id, purchase_order_number);
            create index if not exists ix_purchase_orders_company_order_date
              on purchase_orders (company_id, order_date desc, created_at desc);

            create table if not exists purchase_order_lines (
              id uuid primary key,
              company_id char(7) not null,
              purchase_order_id uuid not null,
              line_number integer not null,
              item_id uuid not null,
              ordered_quantity numeric(18,6) not null,
              uom_code text not null,
              description text null,
              unit_cost numeric(18,6) null,
              created_at timestamptz not null default now(),
              updated_at timestamptz not null default now()
            );

            create unique index if not exists ux_purchase_order_lines_company_order_line
              on purchase_order_lines (company_id, purchase_order_id, line_number);
            create index if not exists ix_purchase_order_lines_company_order
              on purchase_order_lines (company_id, purchase_order_id, line_number);

            -- PO test fixtures insert into bills with this exact shape; entity_number
            -- is needed by the entity-number seed scanner.
            create table if not exists bills (
              id uuid primary key,
              company_id char(7) not null,
              entity_number char(11) null,
              vendor_id uuid null,
              status text not null
            );

            -- Receipt header columns mirror PostgresReceiptDocumentRepository's
            -- SaveDraftAsync / LoadIdentityAsync / BindHeader contract. The PO
            -- governance tests save a receipt draft through that repository, so
            -- the stub cannot be a bare (id, status) table.
            create table if not exists receipts (
              id uuid primary key,
              company_id char(7) not null,
              entity_number char(11) null,
              receipt_number text not null default 'RCPT-PO-TEST',
              vendor_id uuid null,
              warehouse_id uuid null,
              status text not null,
              receipt_date date null,
              vendor_reference text null,
              source_reference text null,
              memo text null,
              created_by_user_id char(7) null,
              created_at timestamptz not null default now(),
              updated_by_user_id char(7) null,
              updated_at timestamptz not null default now(),
              posted_by_user_id char(7) null,
              posted_at timestamptz null
            );

            create table if not exists receipt_lines (
              id uuid primary key,
              company_id char(7) not null,
              receipt_id uuid not null,
              line_number integer not null,
              item_id uuid not null,
              quantity numeric(18,6) not null,
              uom_code text not null,
              tracking_capture_home text null,
              purchase_order_id uuid null,
              purchase_order_line_number integer null,
              created_at timestamptz not null default now(),
              updated_at timestamptz not null default now()
            );

            create table if not exists purchase_order_quantity_discrepancy_lanes (
              id uuid primary key,
              company_id char(7) not null,
              purchase_order_id uuid not null,
              purchase_order_line_number integer not null,
              discrepancy_type text not null,
              investigation_status text not null,
              item_id uuid not null,
              uom_code text not null,
              ordered_quantity numeric(18,6) not null,
              received_quantity numeric(18,6) not null,
              billed_quantity numeric(18,6) not null,
              remaining_to_receive_quantity numeric(18,6) not null,
              remaining_to_bill_quantity numeric(18,6) not null,
              summary text not null,
              first_detected_at timestamptz not null,
              last_detected_at timestamptz not null default now(),
              review_note text null,
              reviewed_by_user_id char(7) null,
              reviewed_at timestamptz null,
              refreshed_by_user_id char(7) not null,
              constraint ck_purchase_order_quantity_discrepancy_lanes_type
                check (discrepancy_type in ('over_received', 'over_billed', 'billed_ahead_of_received')),
              constraint ck_purchase_order_quantity_discrepancy_lanes_status
                check (investigation_status in ('open', 'resolved', 'override_authorized'))
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

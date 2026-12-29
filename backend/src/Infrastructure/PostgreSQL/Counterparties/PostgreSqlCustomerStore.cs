using Citus.Accounting.Application.Abstractions;
using Infrastructure.PostgreSQL.Numbering;
using Npgsql;
using SharedKernel.Persistence;

namespace Infrastructure.PostgreSQL.Counterparties;

/// <summary>
/// PostgreSQL backing for <see cref="ICustomerStore"/>. The base
/// <c>customers</c> table comes from the migration draft (line 673);
/// EnsureSchemaAsync layers on the address-decomposition / tax_id /
/// notes / payment_term columns this UI needs without disturbing rows
/// already in production. Idempotent so a redeploy is safe.
/// </summary>
public sealed class PostgreSqlCustomerStore(PostgreSqlConnectionFactory connections) : ICustomerStore
{
    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        await PostgreSqlCounterpartySchemaChecks.EnsureTableColumnsAsync(
            connections,
            "customers",
            new[]
            {
                "id",
                "company_id",
                "entity_number",
                "customer_number",
                "display_name",
                "default_currency_code",
                "email",
                "phone",
                "address_line",
                "city",
                "province_state",
                "postal_code",
                "country",
                "tax_id",
                "notes",
                "payment_term_id",
                "is_active",
                "created_at",
                "updated_at"
            },
            "Customer schema has not been installed. Apply database migrations before using customer records.",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CustomerRecord>> ListAsync(
        CompanyId companyId,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        var rows = new List<CustomerRecord>();
        await using var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = includeInactive
            ? SelectColumns + " WHERE company_id = @company_id ORDER BY display_name ASC;"
            : SelectColumns + " WHERE company_id = @company_id AND is_active = TRUE ORDER BY display_name ASC;";
        command.Parameters.AddWithValue("company_id", companyId.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Map(reader));
        }
        return rows;
    }

    public async Task<PagedResult<CustomerRecord>> ListPageAsync(
        CompanyId companyId,
        bool includeInactive,
        string? query,
        string? sort,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        var where = new System.Text.StringBuilder("company_id = @company_id");
        if (!includeInactive) where.Append(" AND is_active = TRUE");
        if (!string.IsNullOrWhiteSpace(query))
        {
            where.Append(" AND (display_name ILIKE @query OR COALESCE(customer_number, '') ILIKE @query OR COALESCE(email, '') ILIKE @query)");
        }

        var orderBy = sort switch
        {
            "name_desc" => "display_name DESC, id ASC",
            "created_desc" => "created_at DESC, id DESC",
            _ => "display_name ASC, id ASC"
        };

        await using var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);

        int total;
        await using (var countCommand = connection.CreateCommand())
        {
            countCommand.CommandText = $"SELECT count(*)::int FROM customers WHERE {where};";
            BindParameters(countCommand);
            total = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);
        }

        var items = new List<CustomerRecord>();
        await using (var pageCommand = connection.CreateCommand())
        {
            pageCommand.CommandText = $"{SelectColumns} WHERE {where} ORDER BY {orderBy} LIMIT @limit OFFSET @offset;";
            BindParameters(pageCommand);
            pageCommand.Parameters.AddWithValue("limit", limit);
            pageCommand.Parameters.AddWithValue("offset", offset);
            await using var pageReader = await pageCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await pageReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(Map(pageReader));
            }
        }

        return new PagedResult<CustomerRecord>(items, total);

        void BindParameters(NpgsqlCommand target)
        {
            target.Parameters.AddWithValue("company_id", companyId.Value);
            if (!string.IsNullOrWhiteSpace(query)) target.Parameters.AddWithValue("query", ListPaging.ContainsPattern(query));
        }
    }

    public async Task<CustomerRecord?> GetByIdAsync(
        CompanyId companyId,
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectColumns + " WHERE company_id = @company_id AND id = @id LIMIT 1;";
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("id", customerId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Map(reader) : null;
    }

    public async Task<CustomerRecord> CreateAsync(
        CompanyId companyId,
        CustomerUpsertRequest request,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // entity_number stays as the platform-wide audit identifier
        // (EN+YYYY+5base36, kept for ledger / cross-company references).
        // customer_number is the operator-facing display code drawn from
        // the company-scoped "customer-display" numbering scope (CUS-NNNNNN
        // by default, configurable in Settings → Numbering). The two run
        // off independent scopes so a tenant can reset their CUS- counter
        // mid-year without disturbing the audit chain.
        var customerNumberSeed = await FindCustomerNumberSeedAsync(
            connection, transaction, companyId, cancellationToken).ConfigureAwait(false);
        var customerNumber = await PostgreSqlNumberingSequences.ReserveAsync(
            connection,
            transaction,
            companyId,
            "customer-display",
            "CUS-",
            padding: 6,
            seedNumber: customerNumberSeed,
            cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO customers (
                company_id, entity_number, customer_number, display_name, default_currency_code,
                email, phone, address_line, city, province_state, postal_code, country,
                tax_id, notes, payment_term_id, is_active
            )
            VALUES (
                @company_id, @entity_number, @customer_number, @display_name, @default_currency_code,
                @email, @phone, @address_line, @city, @province_state, @postal_code, @country,
                @tax_id, @notes, @payment_term_id, TRUE
            )
            RETURNING id, company_id, entity_number, customer_number, display_name, default_currency_code,
                      email, phone, address_line, city, province_state, postal_code, country,
                      tax_id, notes, payment_term_id, is_active, created_at, updated_at;
            """;
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("entity_number", GenerateEntityNumber());
        command.Parameters.AddWithValue("customer_number", customerNumber);
        command.Parameters.AddWithValue("display_name", request.DisplayName.Trim());
        command.Parameters.AddWithValue("default_currency_code", request.DefaultCurrencyCode.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("email", (object?)NormalizeOptional(request.Email) ?? DBNull.Value);
        command.Parameters.AddWithValue("phone", (object?)NormalizeOptional(request.Phone) ?? DBNull.Value);
        command.Parameters.AddWithValue("address_line", (object?)NormalizeOptional(request.AddressLine) ?? DBNull.Value);
        command.Parameters.AddWithValue("city", (object?)NormalizeOptional(request.City) ?? DBNull.Value);
        command.Parameters.AddWithValue("province_state", (object?)NormalizeOptional(request.ProvinceState) ?? DBNull.Value);
        command.Parameters.AddWithValue("postal_code", (object?)NormalizeOptional(request.PostalCode) ?? DBNull.Value);
        command.Parameters.AddWithValue("country", (object?)NormalizeOptional(request.Country) ?? DBNull.Value);
        command.Parameters.AddWithValue("tax_id", (object?)NormalizeOptional(request.TaxId) ?? DBNull.Value);
        command.Parameters.AddWithValue("notes", (object?)NormalizeOptional(request.Notes) ?? DBNull.Value);
        command.Parameters.AddWithValue("payment_term_id", (object?)request.PaymentTermId ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Customer insert returned no row.");
        }
        var record = Map(reader);
        await reader.CloseAsync().ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<CustomerRecord?> UpdateAsync(
        CompanyId companyId,
        Guid customerId,
        CustomerUpsertRequest request,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE customers
               SET display_name          = @display_name,
                   default_currency_code = @default_currency_code,
                   email                 = @email,
                   phone                 = @phone,
                   address_line          = @address_line,
                   city                  = @city,
                   province_state        = @province_state,
                   postal_code           = @postal_code,
                   country               = @country,
                   tax_id                = @tax_id,
                   notes                 = @notes,
                   payment_term_id       = @payment_term_id,
                   updated_at            = NOW()
             WHERE company_id = @company_id AND id = @id
            RETURNING id, company_id, entity_number, customer_number, display_name, default_currency_code,
                      email, phone, address_line, city, province_state, postal_code, country,
                      tax_id, notes, payment_term_id, is_active, created_at, updated_at;
            """;
        command.Parameters.AddWithValue("id", customerId);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("display_name", request.DisplayName.Trim());
        command.Parameters.AddWithValue("default_currency_code", request.DefaultCurrencyCode.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("email", (object?)NormalizeOptional(request.Email) ?? DBNull.Value);
        command.Parameters.AddWithValue("phone", (object?)NormalizeOptional(request.Phone) ?? DBNull.Value);
        command.Parameters.AddWithValue("address_line", (object?)NormalizeOptional(request.AddressLine) ?? DBNull.Value);
        command.Parameters.AddWithValue("city", (object?)NormalizeOptional(request.City) ?? DBNull.Value);
        command.Parameters.AddWithValue("province_state", (object?)NormalizeOptional(request.ProvinceState) ?? DBNull.Value);
        command.Parameters.AddWithValue("postal_code", (object?)NormalizeOptional(request.PostalCode) ?? DBNull.Value);
        command.Parameters.AddWithValue("country", (object?)NormalizeOptional(request.Country) ?? DBNull.Value);
        command.Parameters.AddWithValue("tax_id", (object?)NormalizeOptional(request.TaxId) ?? DBNull.Value);
        command.Parameters.AddWithValue("notes", (object?)NormalizeOptional(request.Notes) ?? DBNull.Value);
        command.Parameters.AddWithValue("payment_term_id", (object?)request.PaymentTermId ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Map(reader) : null;
    }

    public async Task<IReadOnlyList<CustomerShippingAddressRecord>> ListShippingAddressHistoryAsync(
        CompanyId companyId,
        Guid customerId,
        int limit,
        CancellationToken cancellationToken)
    {
        var clamped = Math.Clamp(limit, 1, 50);

        // Pull all shipping addresses this customer has received on
        // historical quotes + sales_orders (the only AR-side documents
        // that store shipping_*; invoices don't). Group by the full
        // address tuple so identical addresses collapse, and rank by
        // most-recent-use first then by usage count. Empty / mostly-
        // empty rows are filtered by requiring at least an address line
        // or a city — pure ghost rows aren't worth offering.
        const string sql = """
            with all_addresses as (
              select shipping_address_line,
                     shipping_city,
                     shipping_province_state,
                     shipping_postal_code,
                     shipping_country,
                     document_date as used_on
                from quotes
               where company_id = @company_id
                 and customer_id = @customer_id
                 and (coalesce(shipping_address_line, '') <> ''
                      or coalesce(shipping_city, '') <> '')
              union all
              select shipping_address_line,
                     shipping_city,
                     shipping_province_state,
                     shipping_postal_code,
                     shipping_country,
                     document_date as used_on
                from sales_orders
               where company_id = @company_id
                 and customer_id = @customer_id
                 and (coalesce(shipping_address_line, '') <> ''
                      or coalesce(shipping_city, '') <> '')
            )
            select coalesce(shipping_address_line, '') as address_line,
                   coalesce(shipping_city, '') as city,
                   coalesce(shipping_province_state, '') as province_state,
                   coalesce(shipping_postal_code, '') as postal_code,
                   coalesce(shipping_country, '') as country,
                   count(*)::int as usage_count,
                   max(used_on) as last_used_on
              from all_addresses
             group by 1, 2, 3, 4, 5
             order by max(used_on) desc, count(*) desc
             limit @limit;
            """;

        var rows = new List<CustomerShippingAddressRecord>();
        await using var connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("customer_id", customerId);
        command.Parameters.AddWithValue("limit", clamped);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CustomerShippingAddressRecord(
                AddressLine: NullIfEmpty(reader.GetString(0)),
                City: NullIfEmpty(reader.GetString(1)),
                ProvinceState: NullIfEmpty(reader.GetString(2)),
                PostalCode: NullIfEmpty(reader.GetString(3)),
                Country: NullIfEmpty(reader.GetString(4)),
                UsageCount: reader.GetInt32(5),
                LastUsedOn: reader.GetFieldValue<DateOnly>(6)));
        }
        return rows;

        static string? NullIfEmpty(string s) =>
            string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string GenerateEntityNumber()
    {
        var year = DateTime.UtcNow.Year;
        var seed = Random.Shared.Next(0, (int)EntityNumber.MaxOrdinal + 1);
        return EntityNumber.Create(year, seed).Value;
    }

    // Seed for the customer-display sequence is max(existing) + 1 across
    // this company's customers. Without the seed scan a fresh sequence
    // row would start at 1, but if the operator had already issued
    // CUS-000003 manually (via a prior seed import), we'd hand back
    // CUS-000001 again and trip uq_customers_company_customer_number.
    private static async Task<long> FindCustomerNumberSeedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CompanyId companyId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            select coalesce(
              max(
                case
                  when customer_number ~ '^CUS-[0-9]+$'
                    then substring(customer_number from 5)::bigint
                  else null
                end
              ),
              0
            ) + 1
            from customers
            where company_id = @company_id;
            """;
        command.Parameters.AddWithValue("company_id", companyId.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 1L);
    }

    private const string SelectColumns = """
        SELECT id, company_id, entity_number, customer_number, display_name, default_currency_code,
               email, phone, address_line, city, province_state, postal_code, country,
               tax_id, notes, payment_term_id, is_active, created_at, updated_at
          FROM customers
        """;

    private static CustomerRecord Map(NpgsqlDataReader reader) => new(
        reader.GetGuid(reader.GetOrdinal("id")),
        CompanyId.Parse(reader.GetString(reader.GetOrdinal("company_id"))),
        reader.GetString(reader.GetOrdinal("entity_number")),
        ReadNullable(reader, "customer_number"),
        reader.GetString(reader.GetOrdinal("display_name")),
        reader.GetString(reader.GetOrdinal("default_currency_code")),
        ReadNullable(reader, "email"),
        ReadNullable(reader, "phone"),
        ReadNullable(reader, "address_line"),
        ReadNullable(reader, "city"),
        ReadNullable(reader, "province_state"),
        ReadNullable(reader, "postal_code"),
        ReadNullable(reader, "country"),
        ReadNullable(reader, "tax_id"),
        ReadNullable(reader, "notes"),
        ReadNullableGuid(reader, "payment_term_id"),
        reader.GetBoolean(reader.GetOrdinal("is_active")),
        reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
        reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("updated_at")));

    private static string? ReadNullable(NpgsqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static Guid? ReadNullableGuid(NpgsqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetGuid(ordinal);
    }
}

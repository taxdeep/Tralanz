using System.Text.Json;
using Citus.Accounting.Application.Repositories;
using Citus.Accounting.Domain.Common;
using Npgsql;
using NpgsqlTypes;

namespace Citus.Accounting.Infrastructure.Persistence;

/// <summary>
/// Company-scoped CRUD for journal entry templates backed by the additive
/// journal_entry_templates migration. Templates only store editable draft
/// lines — they never touch posting, numbering, or audit truth.
/// </summary>
public sealed class PostgresJournalEntryTemplateStore : IJournalEntryTemplateStore
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private readonly PostgresConnectionFactory _connections;
    private readonly PostgresExecutionContextAccessor _executionContextAccessor;

    public PostgresJournalEntryTemplateStore(
        PostgresConnectionFactory connections,
        PostgresExecutionContextAccessor executionContextAccessor)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _executionContextAccessor = executionContextAccessor ?? throw new ArgumentNullException(nameof(executionContextAccessor));
    }

    public async Task<IReadOnlyList<JournalEntryTemplate>> ListAsync(
        CompanyId companyId,
        bool activeOnly,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        var items = new List<JournalEntryTemplate>();
        await using var command = scope.CreateCommand(
            """
            select
              id, company_id, name, description, lines, is_active,
              created_at, created_by_user_id, updated_at, updated_by_user_id
            from journal_entry_templates
            where company_id = @company_id
              and (@active_only = false or is_active = true)
            order by is_active desc, updated_at desc, name asc;
            """);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("active_only", activeOnly);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(Map(reader));
        }

        return items;
    }

    public async Task<JournalEntryTemplate?> GetAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        await using var command = scope.CreateCommand(
            """
            select
              id, company_id, name, description, lines, is_active,
              created_at, created_by_user_id, updated_at, updated_by_user_id
            from journal_entry_templates
            where company_id = @company_id and id = @id
            limit 1;
            """);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Map(reader) : null;
    }

    public async Task<JournalEntryTemplate> CreateAsync(
        CompanyId companyId,
        string name,
        string? description,
        IReadOnlyList<JournalEntryTemplateLine> lines,
        string? userId,
        CancellationToken cancellationToken)
    {
        var cleanName = ValidateName(name);
        var linesJson = ValidateLines(lines);
        return await WriteAsync(
            companyId,
            Guid.Empty,
            cleanName,
            description,
            linesJson,
            isActive: true,
            userId,
            isCreate: true,
            cancellationToken)
            ?? throw new InvalidOperationException("Journal entry template could not be created.");
    }

    public Task<JournalEntryTemplate?> UpdateAsync(
        CompanyId companyId,
        Guid id,
        string name,
        string? description,
        IReadOnlyList<JournalEntryTemplateLine> lines,
        bool isActive,
        string? userId,
        CancellationToken cancellationToken)
    {
        var cleanName = ValidateName(name);
        var linesJson = ValidateLines(lines);
        return WriteAsync(
            companyId,
            id,
            cleanName,
            description,
            linesJson,
            isActive,
            userId,
            isCreate: false,
            cancellationToken);
    }

    public async Task<bool> DeleteAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        await using var command = scope.CreateCommand(
            """
            delete from journal_entry_templates
            where company_id = @company_id and id = @id;
            """);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("id", id);

        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async Task<JournalEntryTemplate?> WriteAsync(
        CompanyId companyId,
        Guid id,
        string name,
        string? description,
        string linesJson,
        bool isActive,
        string? userId,
        bool isCreate,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(
            _connections,
            _executionContextAccessor,
            cancellationToken);

        var sql = isCreate
            ? """
              insert into journal_entry_templates
                (company_id, name, description, lines, created_by_user_id, updated_by_user_id)
              values
                (@company_id, @name, @description, @lines::jsonb, @user_id, @user_id)
              returning
                id, company_id, name, description, lines, is_active,
                created_at, created_by_user_id, updated_at, updated_by_user_id;
              """
            : """
              update journal_entry_templates
                 set name = @name,
                     description = @description,
                     lines = @lines::jsonb,
                     is_active = @is_active,
                     updated_at = now(),
                     updated_by_user_id = @user_id
               where company_id = @company_id and id = @id
              returning
                id, company_id, name, description, lines, is_active,
                created_at, created_by_user_id, updated_at, updated_by_user_id;
              """;

        try
        {
            await using var command = scope.CreateCommand(sql);
            command.Parameters.AddWithValue("company_id", companyId.Value);
            command.Parameters.AddWithValue("name", name);
            command.Parameters.AddWithValue("description", string.IsNullOrWhiteSpace(description) ? DBNull.Value : description.Trim());
            command.Parameters.AddWithValue("lines", NpgsqlDbType.Jsonb, linesJson);
            command.Parameters.AddWithValue("user_id", string.IsNullOrWhiteSpace(userId) ? DBNull.Value : userId.Trim());
            if (!isCreate)
            {
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("is_active", isActive);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Journal entry template was not found in the active company context.");
            }

            return Map(reader);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            throw new InvalidOperationException($"A journal entry template named '{name}' already exists in this company.");
        }
    }

    private static string ValidateName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("Template name is required.");
        }
        if (trimmed.Length > 200)
        {
            throw new InvalidOperationException("Template name must be 200 characters or fewer.");
        }
        return trimmed;
    }

    private static string ValidateLines(IReadOnlyList<JournalEntryTemplateLine>? lines)
    {
        if (lines is null || lines.Count == 0)
        {
            throw new InvalidOperationException("A template needs at least one line.");
        }
        if (lines.Count > 100)
        {
            throw new InvalidOperationException("A template can hold at most 100 lines.");
        }

        var normalized = new List<JournalEntryTemplateLine>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.AccountId == Guid.Empty)
            {
                throw new InvalidOperationException($"Template line {i + 1} is missing an account.");
            }
            var direction = line.Direction?.Trim().ToLowerInvariant();
            if (direction is not ("debit" or "credit"))
            {
                throw new InvalidOperationException($"Template line {i + 1} must specify debit or credit direction.");
            }
            var amountMode = line.AmountMode?.Trim().ToLowerInvariant();
            if (amountMode is not ("fixed" or "blank"))
            {
                throw new InvalidOperationException($"Template line {i + 1} must specify fixed or blank amount mode.");
            }
            if (line.Amount < 0m)
            {
                throw new InvalidOperationException($"Template line {i + 1} cannot have a negative amount.");
            }

            normalized.Add(line with
            {
                LineNumber = i + 1,
                Direction = direction!,
                AmountMode = amountMode!,
                AccountCode = line.AccountCode?.Trim() ?? string.Empty,
                AccountName = line.AccountName?.Trim() ?? string.Empty,
                Description = line.Description ?? string.Empty,
                Memo = line.Memo ?? string.Empty,
            });
        }

        return JsonSerializer.Serialize(normalized, WireJson);
    }

    private static JournalEntryTemplate Map(NpgsqlDataReader reader)
    {
        var rawLines = reader.GetString(reader.GetOrdinal("lines"));
        var lines = JsonSerializer.Deserialize<List<JournalEntryTemplateLine>>(rawLines, WireJson)
                    ?? new List<JournalEntryTemplateLine>();

        return new JournalEntryTemplate(
            reader.GetGuid(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("company_id")).Trim(),
            reader.GetString(reader.GetOrdinal("name")),
            reader.IsDBNull(reader.GetOrdinal("description")) ? string.Empty : reader.GetString(reader.GetOrdinal("description")),
            lines,
            reader.GetBoolean(reader.GetOrdinal("is_active")),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
            reader.IsDBNull(reader.GetOrdinal("created_by_user_id")) ? null : reader.GetString(reader.GetOrdinal("created_by_user_id")).Trim(),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("updated_at")),
            reader.IsDBNull(reader.GetOrdinal("updated_by_user_id")) ? null : reader.GetString(reader.GetOrdinal("updated_by_user_id")).Trim());
    }
}

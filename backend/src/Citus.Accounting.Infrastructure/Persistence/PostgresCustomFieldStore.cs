using System.Text.Json;
using Citus.Accounting.Application.CustomFields;
using Citus.Accounting.Application.Repositories;
using Citus.Platform.Core.Webhooks;
using Citus.Platform.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;
using SharedKernel.Identity;

namespace Citus.Accounting.Infrastructure.Persistence;

/// <summary>
/// Company-scoped persistence for P2.1 custom field definitions and side-car
/// values, backed by the additive <c>2026-12-30-custom-fields.sql</c>
/// migration. Values are stored as a JSON object keyed by field_key; every
/// statement filters on <c>company_id</c> so tenant isolation holds even on a
/// connection without row-level security.
/// </summary>
public sealed class PostgresCustomFieldStore : ICustomFieldStore
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private const string DefinitionColumns =
        """
        id, company_id, entity_name, field_key, label, field_type, options, validation,
        read_permission, write_permission, display_order, is_active,
        created_at, created_by_user_id, updated_at, updated_by_user_id
        """;

    private readonly PostgresConnectionFactory _connections;
    private readonly PostgresExecutionContextAccessor _executionContextAccessor;
    private readonly PostgresWebhookStore? _webhooks;

    public PostgresCustomFieldStore(
        PostgresConnectionFactory connections,
        PostgresExecutionContextAccessor executionContextAccessor,
        PostgresWebhookStore? webhooks = null)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _executionContextAccessor = executionContextAccessor ?? throw new ArgumentNullException(nameof(executionContextAccessor));
        _webhooks = webhooks;
    }

    // ------------------------------------------------------------------
    // Definitions
    // ------------------------------------------------------------------

    public async Task<IReadOnlyList<CustomFieldDefinitionRecord>> ListDefinitionsAsync(
        CompanyId companyId,
        string? entityName,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        await using var command = Command(
            scope.Connection,
            scope.Transaction,
            $"""
            select {DefinitionColumns}
            from custom_field_definitions
            where company_id = @company_id
              and (@entity_name is null or entity_name = @entity_name)
              and (@include_inactive = true or is_active = true)
            order by entity_name asc, display_order asc, field_key asc;
            """);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.Add(new NpgsqlParameter("entity_name", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(entityName) ? DBNull.Value : entityName,
        });
        command.Parameters.AddWithValue("include_inactive", includeInactive);

        var items = new List<CustomFieldDefinitionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(MapDefinition(reader));
        }

        return items;
    }

    public async Task<CustomFieldDefinitionRecord?> GetDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        await using var command = Command(
            scope.Connection,
            scope.Transaction,
            $"""
            select {DefinitionColumns}
            from custom_field_definitions
            where company_id = @company_id and id = @id
            limit 1;
            """);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapDefinition(reader) : null;
    }

    public async Task<CustomFieldDefinitionRecord> CreateDefinitionAsync(
        CompanyId companyId,
        CustomFieldDefinitionDraft draft,
        string? userId,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        await using var command = Command(
            scope.Connection,
            scope.Transaction,
            $"""
            insert into custom_field_definitions
              (company_id, entity_name, field_key, label, field_type, options, validation,
               read_permission, write_permission, display_order, is_active,
               created_by_user_id, updated_by_user_id)
            values
              (@company_id, @entity_name, @field_key, @label, @field_type, @options::jsonb, @validation::jsonb,
               @read_permission, @write_permission, @display_order, @is_active,
               @user_id, @user_id)
            returning {DefinitionColumns};
            """);
        BindDefinition(command, companyId, draft, userId);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Custom field definition insert returned no row.");
            }

            return MapDefinition(reader);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            throw DuplicateKey(draft);
        }
    }

    public async Task<CustomFieldDefinitionRecord?> UpdateDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CustomFieldDefinitionDraft draft,
        string? userId,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        await using var command = Command(
            scope.Connection,
            scope.Transaction,
            $"""
            update custom_field_definitions
               set entity_name = @entity_name,
                   field_key = @field_key,
                   label = @label,
                   field_type = @field_type,
                   options = @options::jsonb,
                   validation = @validation::jsonb,
                   read_permission = @read_permission,
                   write_permission = @write_permission,
                   display_order = @display_order,
                   is_active = @is_active,
                   updated_at = now(),
                   updated_by_user_id = @user_id
             where company_id = @company_id and id = @id
            returning {DefinitionColumns};
            """);
        BindDefinition(command, companyId, draft, userId);
        command.Parameters.AddWithValue("id", id);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? MapDefinition(reader) : null;
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            throw DuplicateKey(draft);
        }
    }

    public async Task<CustomFieldDefinitionRecord?> SetDefinitionActiveAsync(
        CompanyId companyId,
        Guid id,
        bool isActive,
        string? userId,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        await using var command = Command(
            scope.Connection,
            scope.Transaction,
            $"""
            update custom_field_definitions
               set is_active = @is_active,
                   updated_at = now(),
                   updated_by_user_id = @user_id
             where company_id = @company_id and id = @id
            returning {DefinitionColumns};
            """);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("is_active", isActive);
        command.Parameters.AddWithValue("user_id", (object?)NormalizeUserId(userId) ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapDefinition(reader) : null;
    }

    public async Task<CustomFieldDeleteOutcome> DeleteDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        var transaction = scope.Transaction;
        var ownsTransaction = transaction is null;
        if (ownsTransaction)
        {
            transaction = await scope.Connection.BeginTransactionAsync(cancellationToken);
        }

        try
        {
            string? entityName = null;
            string? fieldKey = null;
            await using (var lookup = Command(
                scope.Connection,
                transaction,
                "select entity_name, field_key from custom_field_definitions where company_id = @company_id and id = @id for update;"))
            {
                lookup.Parameters.AddWithValue("company_id", companyId.Value);
                lookup.Parameters.AddWithValue("id", id);
                await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    entityName = reader.GetString(0);
                    fieldKey = reader.GetString(1);
                }
            }

            // Reader must be disposed before rolling back (Npgsql keeps the
            // connection busy while a reader is open).
            if (entityName is null || fieldKey is null)
            {
                if (ownsTransaction) await transaction!.RollbackAsync(cancellationToken);
                return CustomFieldDeleteOutcome.NotFound;
            }

            await using (var hasValues = Command(
                scope.Connection,
                transaction,
                """
                select exists (
                  select 1 from custom_field_values
                  where company_id = @company_id
                    and entity_name = @entity_name
                    and values ? @field_key
                );
                """))
            {
                hasValues.Parameters.AddWithValue("company_id", companyId.Value);
                hasValues.Parameters.AddWithValue("entity_name", entityName);
                hasValues.Parameters.AddWithValue("field_key", fieldKey);
                var exists = (bool)(await hasValues.ExecuteScalarAsync(cancellationToken) ?? false);
                if (exists)
                {
                    if (ownsTransaction) await transaction!.RollbackAsync(cancellationToken);
                    return CustomFieldDeleteOutcome.HasValues;
                }
            }

            await using (var delete = Command(
                scope.Connection,
                transaction,
                "delete from custom_field_definitions where company_id = @company_id and id = @id;"))
            {
                delete.Parameters.AddWithValue("company_id", companyId.Value);
                delete.Parameters.AddWithValue("id", id);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            if (ownsTransaction)
            {
                await transaction!.CommitAsync(cancellationToken);
            }

            return CustomFieldDeleteOutcome.Deleted;
        }
        catch
        {
            if (ownsTransaction && transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            throw;
        }
        finally
        {
            if (ownsTransaction && transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    // ------------------------------------------------------------------
    // Values
    // ------------------------------------------------------------------

    public async Task<CustomFieldValueSnapshot> GetValuesAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken)
    {
        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        await using var command = Command(
            scope.Connection,
            scope.Transaction,
            """
            select values, updated_at, updated_by_user_id
            from custom_field_values
            where company_id = @company_id
              and entity_name = @entity_name
              and entity_id = @entity_id
            limit 1;
            """);
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("entity_name", entityName);
        command.Parameters.AddWithValue("entity_id", entityId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new CustomFieldValueSnapshot(new Dictionary<string, JsonElement>(StringComparer.Ordinal), null, null);
        }

        var rawValues = reader.GetString(0);
        var updatedAt = reader.GetFieldValue<DateTimeOffset>(1);
        var updatedBy = reader.IsDBNull(2) ? null : reader.GetString(2).Trim();
        return new CustomFieldValueSnapshot(ParseValues(rawValues), updatedAt, updatedBy);
    }

    public async Task<CustomFieldValueSnapshot> SaveValuesAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlyDictionary<string, JsonElement> auditBefore,
        IReadOnlyDictionary<string, JsonElement> auditAfter,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        var valuesJson = JsonSerializer.Serialize(values, WireJson);
        var auditPayload = JsonSerializer.Serialize(new
        {
            entityName,
            entityId,
            before = auditBefore,
            after = auditAfter,
        });

        await using var scope = await PostgresCommandScope.CreateAsync(_connections, _executionContextAccessor, cancellationToken);
        var transaction = scope.Transaction;
        var ownsTransaction = transaction is null;
        if (ownsTransaction)
        {
            transaction = await scope.Connection.BeginTransactionAsync(cancellationToken);
        }

        try
        {
            CustomFieldValueSnapshot snapshot;
            await using (var upsert = Command(
                scope.Connection,
                transaction,
                """
                insert into custom_field_values
                  (company_id, entity_name, entity_id, values, updated_at, updated_by_user_id)
                values
                  (@company_id, @entity_name, @entity_id, @values::jsonb, now(), @user_id)
                on conflict (company_id, entity_name, entity_id) do update
                  set values = excluded.values,
                      updated_at = now(),
                      updated_by_user_id = excluded.updated_by_user_id
                returning values, updated_at, updated_by_user_id;
                """))
            {
                upsert.Parameters.AddWithValue("company_id", companyId.Value);
                upsert.Parameters.AddWithValue("entity_name", entityName);
                upsert.Parameters.AddWithValue("entity_id", entityId);
                upsert.Parameters.Add(new NpgsqlParameter("values", NpgsqlDbType.Jsonb) { Value = valuesJson });
                upsert.Parameters.AddWithValue("user_id", (object?)NormalizeUserId(actorUserId) ?? DBNull.Value);

                await using var reader = await upsert.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new InvalidOperationException("Custom field value upsert returned no row.");
                }

                var stored = reader.GetString(0);
                var updatedAt = reader.GetFieldValue<DateTimeOffset>(1);
                var updatedBy = reader.IsDBNull(2) ? null : reader.GetString(2).Trim();
                snapshot = new CustomFieldValueSnapshot(ParseValues(stored), updatedAt, updatedBy);
            }

            await using (var audit = Command(
                scope.Connection,
                transaction,
                """
                insert into audit_logs (
                  id, company_id, actor_type, actor_id, entity_type, entity_id, action, payload
                )
                values (
                  @id, @company_id, 'user', @actor_id, 'custom_field_value', @entity_id,
                  'custom_field_value.updated', @payload::jsonb
                );
                """))
            {
                audit.Parameters.AddWithValue("id", Guid.NewGuid());
                audit.Parameters.AddWithValue("company_id", companyId.Value);
                audit.Parameters.AddWithValue("actor_id", (object?)NormalizeUserId(actorUserId) ?? DBNull.Value);
                // audit_logs.entity_id is text (uuid-formatted string for value rows).
                audit.Parameters.AddWithValue("entity_id", entityId.ToString("D"));
                audit.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = auditPayload });
                await audit.ExecuteNonQueryAsync(cancellationToken);
            }

            // P2.4: emit the platform outbox event in the same transaction when
            // webhooks are registered. Best-effort so an outbox failure cannot
            // undo a valid custom field save. No field values in the payload.
            if (_webhooks is not null)
            {
                try
                {
                    await _webhooks.WriteOutboxAsync(
                        scope.Connection,
                        transaction,
                        companyId.Value,
                        WebhookEventCatalog.CustomFieldValueUpdated,
                        JsonSerializer.SerializeToElement(
                            new
                            {
                                entityName,
                                entityId,
                                fieldKeys = values.Keys.ToArray(),
                                updatedBy = NormalizeUserId(actorUserId),
                            },
                            WireJson),
                        cancellationToken);
                }
                catch
                {
                    // Outbox emission must not fail the domain write.
                }
            }

            if (ownsTransaction)
            {
                await transaction!.CommitAsync(cancellationToken);
            }

            return snapshot;
        }
        catch
        {
            if (ownsTransaction && transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            throw;
        }
        finally
        {
            if (ownsTransaction && transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    // ------------------------------------------------------------------
    // Mapping / binding helpers
    // ------------------------------------------------------------------

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        if (transaction is not null)
        {
            command.Transaction = transaction;
        }

        return command;
    }

    private static void BindDefinition(
        NpgsqlCommand command,
        CompanyId companyId,
        CustomFieldDefinitionDraft draft,
        string? userId)
    {
        command.Parameters.AddWithValue("company_id", companyId.Value);
        command.Parameters.AddWithValue("entity_name", draft.EntityName);
        command.Parameters.AddWithValue("field_key", draft.FieldKey);
        command.Parameters.AddWithValue("label", draft.Label);
        command.Parameters.AddWithValue("field_type", draft.FieldType);
        command.Parameters.Add(new NpgsqlParameter("options", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(draft.Options, WireJson),
        });
        command.Parameters.Add(new NpgsqlParameter("validation", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(draft.Validation, WireJson),
        });
        command.Parameters.Add(new NpgsqlParameter("read_permission", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(draft.ReadPermission) ? DBNull.Value : draft.ReadPermission,
        });
        command.Parameters.Add(new NpgsqlParameter("write_permission", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(draft.WritePermission) ? DBNull.Value : draft.WritePermission,
        });
        command.Parameters.AddWithValue("display_order", draft.DisplayOrder);
        command.Parameters.AddWithValue("is_active", draft.IsActive);
        command.Parameters.Add(new NpgsqlParameter("user_id", NpgsqlDbType.Char)
        {
            Value = (object?)NormalizeUserId(userId) ?? DBNull.Value,
        });
    }

    private static CustomFieldDefinitionRecord MapDefinition(NpgsqlDataReader reader)
    {
        var optionsRaw = reader.GetString(reader.GetOrdinal("options"));
        var options = JsonSerializer.Deserialize<List<CustomFieldOption>>(optionsRaw, WireJson)
                      ?? new List<CustomFieldOption>();
        var validationRaw = reader.GetString(reader.GetOrdinal("validation"));
        var validation = JsonSerializer.Deserialize<CustomFieldValidationRules>(validationRaw, WireJson)
                         ?? new CustomFieldValidationRules();

        return new CustomFieldDefinitionRecord(
            reader.GetGuid(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("company_id")).Trim(),
            reader.GetString(reader.GetOrdinal("entity_name")),
            reader.GetString(reader.GetOrdinal("field_key")),
            reader.GetString(reader.GetOrdinal("label")),
            reader.GetString(reader.GetOrdinal("field_type")),
            options,
            validation,
            reader.IsDBNull(reader.GetOrdinal("read_permission")) ? null : reader.GetString(reader.GetOrdinal("read_permission")).Trim(),
            reader.IsDBNull(reader.GetOrdinal("write_permission")) ? null : reader.GetString(reader.GetOrdinal("write_permission")).Trim(),
            reader.GetInt32(reader.GetOrdinal("display_order")),
            reader.GetBoolean(reader.GetOrdinal("is_active")),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
            reader.IsDBNull(reader.GetOrdinal("created_by_user_id")) ? null : reader.GetString(reader.GetOrdinal("created_by_user_id")).Trim(),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("updated_at")),
            reader.IsDBNull(reader.GetOrdinal("updated_by_user_id")) ? null : reader.GetString(reader.GetOrdinal("updated_by_user_id")).Trim());
    }

    private static IReadOnlyDictionary<string, JsonElement> ParseValues(string raw)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        using var document = JsonDocument.Parse(raw);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            result[property.Name] = property.Value.Clone();
        }

        return result;
    }

    private static string? NormalizeUserId(string? userId) =>
        string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();

    private static CustomFieldDuplicateKeyException DuplicateKey(CustomFieldDefinitionDraft draft) =>
        new($"A custom field with key '{draft.FieldKey}' already exists for '{draft.EntityName}' in this company.");
}

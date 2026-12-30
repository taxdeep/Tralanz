using System.Text.Json;
using Citus.Platform.Core.ApiKeys;
using Npgsql;
using NpgsqlTypes;

namespace Citus.Platform.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL persistence for P2.3 API keys, backed by the additive
/// <c>2026-12-30-phase2-api-keys.sql</c> migration (table
/// <c>platform_api_keys</c>). Only the SHA-256 hash and 8-character display
/// prefix are stored; the plaintext token never reaches this layer.
/// Management methods always filter on an explicit <c>company_id</c>;
/// authentication lookup by hash runs across tenants on the platform
/// connection (tenant bypass) and then pins <c>app.company_id</c> before
/// reading the owning company row.
/// </summary>
public sealed class PostgresApiKeyStore : IApiKeyStore
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private const string ColumnList =
        "id, company_id, name, key_prefix, scopes, created_by_user_id, created_at, " +
        "last_used_at, expires_at, revoked_at, revoked_by_user_id";

    private readonly PlatformPostgresConnectionFactory _connections;

    public PostgresApiKeyStore(PlatformPostgresConnectionFactory connections)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    public async Task<PlatformApiKeyRecord> CreateAsync(
        PlatformApiKeyCreateRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PlatformApiKeyRecord created;
            await using (var insert = Command(
                connection,
                transaction,
                $"""
                insert into platform_api_keys
                  (company_id, name, key_prefix, key_hash, scopes, created_by_user_id, expires_at)
                values
                  (@company_id, @name, @key_prefix, @key_hash, @scopes, @created_by_user_id, @expires_at)
                returning {ColumnList};
                """))
            {
                insert.Parameters.Add(NpgsqlText("company_id", request.CompanyId));
                insert.Parameters.Add(NpgsqlText("name", request.Name));
                insert.Parameters.Add(NpgsqlText("key_prefix", request.KeyPrefix));
                insert.Parameters.Add(NpgsqlText("key_hash", request.KeyHash));
                insert.Parameters.Add(new NpgsqlParameter("scopes", NpgsqlDbType.Array | NpgsqlDbType.Text)
                {
                    Value = request.Scopes.ToArray(),
                });
                insert.Parameters.Add(NullableText("created_by_user_id", request.CreatedByUserId));
                insert.Parameters.Add(new NpgsqlParameter("expires_at", NpgsqlDbType.TimestampTz)
                {
                    Value = (object?)request.ExpiresAt ?? DBNull.Value,
                });

                await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new InvalidOperationException("API key insert returned no row.");
                }

                created = Map(reader);
            }

            await InsertAuditAsync(
                connection,
                transaction,
                created.CompanyId,
                request.CreatedByUserId,
                created.Id,
                "api_key.created",
                JsonSerializer.SerializeToElement(
                    new
                    {
                        apiKeyId = created.Id,
                        name = created.Name,
                        keyPrefix = created.KeyPrefix,
                        scopes = created.Scopes,
                        expiresAt = created.ExpiresAt,
                    },
                    WireJson),
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return created;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<PlatformApiKeyRecord>> ListAsync(
        string companyId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {ColumnList}
            from platform_api_keys
            where company_id = @company_id
            order by created_at desc, id desc;
            """);
        command.Parameters.Add(NpgsqlText("company_id", companyId));

        var rows = new List<PlatformApiKeyRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(Map(reader));
        }

        return rows;
    }

    public async Task<PlatformApiKeyRecord?> GetAsync(
        string companyId,
        Guid id,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {ColumnList}
            from platform_api_keys
            where company_id = @company_id and id = @id
            limit 1;
            """);
        command.Parameters.Add(NpgsqlText("company_id", companyId));
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id });

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Map(reader) : null;
    }

    public async Task<ApiKeyRevokeOutcome> RevokeAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PlatformApiKeyRecord? existing = null;
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select {ColumnList}
                from platform_api_keys
                where company_id = @company_id and id = @id
                for update;
                """))
            {
                select.Parameters.Add(NpgsqlText("company_id", companyId));
                select.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existing = Map(reader);
                }
            }

            if (existing is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.NotFound, null);
            }

            if (existing.RevokedAt is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.AlreadyRevoked, existing);
            }

            PlatformApiKeyRecord revoked;
            await using (var update = Command(
                connection,
                transaction,
                $"""
                update platform_api_keys
                   set revoked_at = now(),
                       revoked_by_user_id = @actor
                 where company_id = @company_id and id = @id
                returning {ColumnList};
                """))
            {
                update.Parameters.Add(NullableText("actor", actorUserId));
                update.Parameters.Add(NpgsqlText("company_id", companyId));
                update.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id });
                await using var reader = await update.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.NotFound, null);
                }

                revoked = Map(reader);
            }

            await InsertAuditAsync(
                connection,
                transaction,
                revoked.CompanyId,
                actorUserId,
                revoked.Id,
                "api_key.revoked",
                JsonSerializer.SerializeToElement(
                    new
                    {
                        apiKeyId = revoked.Id,
                        name = revoked.Name,
                        keyPrefix = revoked.KeyPrefix,
                        revokedAt = revoked.RevokedAt,
                    },
                    WireJson),
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.Revoked, revoked);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<PlatformApiKeyAuthRecord?> FindByHashAsync(
        string keyHash,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PlatformApiKeyRecord? key = null;
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select {ColumnList}
                from platform_api_keys
                where key_hash = @key_hash
                limit 1;
                """))
            {
                select.Parameters.Add(NpgsqlText("key_hash", keyHash));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    key = Map(reader);
                }
            }

            if (key is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            // Pin the tenant for the rest of this transaction (RLS) before
            // reading the owning company row.
            await using (var pin = Command(
                connection,
                transaction,
                "select set_config('app.company_id', @company_id, true);"))
            {
                pin.Parameters.Add(NpgsqlText("company_id", key.CompanyId));
                await pin.ExecuteNonQueryAsync(cancellationToken);
            }

            string? companyName = null;
            string? companyCode = null;
            string? companyStatus = null;
            await using (var company = Command(
                connection,
                transaction,
                """
                select legal_name, entity_number, status
                from companies
                where id = @company_id
                limit 1;
                """))
            {
                company.Parameters.Add(NpgsqlText("company_id", key.CompanyId));
                await using var reader = await company.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    companyName = reader.GetString(0).Trim();
                    companyCode = reader.GetString(1).Trim().ToUpperInvariant();
                    companyStatus = reader.GetString(2).Trim().ToLowerInvariant();
                }
            }

            await transaction.CommitAsync(cancellationToken);
            if (companyName is null || companyCode is null || companyStatus is null)
            {
                return null;
            }

            return new PlatformApiKeyAuthRecord(key, companyName, companyCode, companyStatus);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task TouchLastUsedAsync(Guid keyId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            """
            update platform_api_keys
               set last_used_at = @now
             where id = @id
               and revoked_at is null
               and (last_used_at is null or last_used_at < @stale_before);
            """);
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now });
        command.Parameters.Add(new NpgsqlParameter("stale_before", NpgsqlDbType.TimestampTz)
        {
            Value = now.AddSeconds(-60),
        });
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = keyId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string companyId,
        string? actorUserId,
        Guid keyId,
        string action,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            insert into audit_logs (id, company_id, actor_type, actor_id, entity_type, entity_id, action, payload)
            values (@id, @company_id, @actor_type, @actor_id, 'api_key', @entity_id, @action, @payload::jsonb);
            """);
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = Guid.NewGuid() });
        command.Parameters.Add(NpgsqlText("company_id", companyId));
        command.Parameters.Add(new NpgsqlParameter("actor_type", NpgsqlDbType.Text)
        {
            Value = actorUserId is null ? "system" : "user",
        });
        command.Parameters.Add(NullableText("actor_id", actorUserId));
        command.Parameters.Add(NpgsqlText("entity_id", keyId.ToString("D")));
        command.Parameters.Add(NpgsqlText("action", action));
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb)
        {
            Value = payload.GetRawText(),
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PlatformApiKeyRecord Map(NpgsqlDataReader reader) => new(
        Id: reader.GetGuid(reader.GetOrdinal("id")),
        CompanyId: reader.GetString(reader.GetOrdinal("company_id")).Trim(),
        Name: reader.GetString(reader.GetOrdinal("name")),
        KeyPrefix: reader.GetString(reader.GetOrdinal("key_prefix")),
        Scopes: reader.GetFieldValue<string[]>(reader.GetOrdinal("scopes")),
        CreatedByUserId: ReadNullableTrimmedString(reader, "created_by_user_id"),
        CreatedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
        LastUsedAt: ReadNullableTimestamp(reader, "last_used_at"),
        ExpiresAt: ReadNullableTimestamp(reader, "expires_at"),
        RevokedAt: ReadNullableTimestamp(reader, "revoked_at"),
        RevokedByUserId: ReadNullableTrimmedString(reader, "revoked_by_user_id"));

    private static string? ReadNullableTrimmedString(NpgsqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal).Trim();
    }

    private static DateTimeOffset? ReadNullableTimestamp(NpgsqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
    }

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

    private static NpgsqlParameter NpgsqlText(string name, string value) =>
        new(name, NpgsqlDbType.Text) { Value = value };

    private static NpgsqlParameter NullableText(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };
}

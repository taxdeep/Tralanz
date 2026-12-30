using System.Text.Json;
using Citus.Accounting.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;
using SharedKernel.Identity;

namespace Citus.Accounting.Infrastructure.Persistence;

/// <summary>
/// Writes the <c>customer.created</c> audit row for customer master creation.
/// Shared by the signed-session UI endpoint and the API-key <c>/api/v1</c>
/// endpoint so both paths leave the same audit trail.
/// </summary>
public sealed class PostgresCustomerAuditWriter(PostgresConnectionFactory connections) : ICustomerAuditWriter
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    public async Task WriteCreatedAsync(
        CompanyId companyId,
        CustomerAuditActor actor,
        CustomerRecord customer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(customer);

        var actorType = actor.ApiKeyId is not null
            ? "api_key"
            : actor.UserId is not null ? "user" : "system";

        var payload = JsonSerializer.SerializeToElement(
            new
            {
                customerId = customer.Id,
                entityNumber = customer.EntityNumber,
                customerNumber = customer.CustomerNumber,
                displayName = customer.DisplayName,
                source = actor.ApiKeyId is not null ? "api_v1" : "session",
                apiKeyId = actor.ApiKeyId,
                keyPrefix = actor.KeyPrefix,
            },
            WireJson);

        await using var connection = await connections.OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            insert into audit_logs (id, company_id, actor_type, actor_id, entity_type, entity_id, action, payload)
            values (@id, @company_id, @actor_type, @actor_id, 'customer', @entity_id, 'customer.created', @payload::jsonb);
            """;
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = Guid.NewGuid() });
        command.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId.Value });
        command.Parameters.Add(new NpgsqlParameter("actor_type", NpgsqlDbType.Text) { Value = actorType });
        command.Parameters.Add(new NpgsqlParameter("actor_id", NpgsqlDbType.Text)
        {
            Value = (object?)actor.UserId ?? DBNull.Value,
        });
        command.Parameters.Add(new NpgsqlParameter("entity_id", NpgsqlDbType.Text) { Value = customer.Id.ToString("D") });
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = payload.GetRawText() });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

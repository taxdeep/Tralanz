using System.Text.Json;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Jobs;
using Citus.Platform.Core.Webhooks;
using Npgsql;
using NpgsqlTypes;

namespace Citus.Platform.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL persistence for P2.4 webhooks, backed by the additive
/// <c>2026-12-30-phase2-webhooks.sql</c> migration. Subscription secrets are
/// encrypted with <see cref="IPlatformSecretProtector"/> and are only ever
/// returned in plaintext by the create / rotate-secret response.
/// <seealso cref="IPlatformEventPublisher"/> is implemented here so terminal
/// job events flow into <c>platform_outbox_events</c>.
/// </summary>
public sealed class PostgresWebhookStore : IWebhookStore, IPlatformEventPublisher
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private const string SubscriptionColumns =
        "id, company_id, name, target_url, event_types, secret_encrypted, is_active, description, " +
        "created_at, created_by_user_id, updated_at, updated_by_user_id";

    private const string DeliveryColumns =
        "id, company_id, subscription_id, event_id, event_type, status, attempts, next_attempt_at, " +
        "last_status_code, last_error, response_excerpt, created_at, completed_at";

    private readonly PlatformPostgresConnectionFactory _connections;
    private readonly IPlatformSecretProtector _protector;

    public PostgresWebhookStore(
        PlatformPostgresConnectionFactory connections,
        IPlatformSecretProtector protector)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    // ------------------------------------------------------------------
    // Outbox / IPlatformEventPublisher
    // ------------------------------------------------------------------

    public async Task<Guid> PublishOutboxAsync(
        string companyId,
        string eventType,
        JsonElement data,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(companyId))
        {
            throw new ArgumentException("Company id is required.", nameof(companyId));
        }

        var normalized = eventType?.Trim() ?? string.Empty;
        if (!WebhookEventCatalog.IsKnown(normalized))
        {
            throw new ArgumentException($"Unknown webhook event type '{eventType}'.", nameof(eventType));
        }

        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        return await WriteOutboxAsync(connection, null, companyId.Trim(), normalized, data, cancellationToken);
    }

    /// <summary>
    /// Writes an outbox row on a caller-owned connection/transaction so event
    /// publication can participate in the same atomic unit as the domain write.
    /// </summary>
    public async Task<Guid> WriteOutboxAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string companyId,
        string eventType,
        JsonElement data,
        CancellationToken cancellationToken = default)
    {
        var eventId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.UtcNow;
        var envelope = WebhookEventCatalog.BuildEnvelope(eventId, eventType, companyId, occurredAt, data);

        await using var insert = Command(
            connection,
            transaction,
            """
            insert into platform_outbox_events (id, company_id, event_type, payload, occurred_at)
            values (@id, @company_id, @event_type, @payload::jsonb, @occurred_at);
            """);
        insert.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = eventId });
        insert.Parameters.Add(Text("company_id", companyId));
        insert.Parameters.Add(Text("event_type", eventType));
        insert.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb)
        {
            Value = envelope.GetRawText(),
        });
        insert.Parameters.Add(new NpgsqlParameter("occurred_at", NpgsqlDbType.TimestampTz) { Value = occurredAt });
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return eventId;
    }

    async Task IPlatformEventPublisher.PublishAsync(
        string eventType,
        string? companyId,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(companyId) || !WebhookEventCatalog.IsKnown(eventType))
        {
            return;
        }

        try
        {
            await PublishOutboxAsync(companyId.Trim(), eventType.Trim(), data, cancellationToken);
        }
        catch
        {
            // Event publication is best-effort and must never undo the state transition.
        }
    }

    // ------------------------------------------------------------------
    // Subscriptions
    // ------------------------------------------------------------------

    public async Task<IReadOnlyList<WebhookSubscriptionRecord>> ListSubscriptionsAsync(
        string companyId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {SubscriptionColumns}
            from platform_webhook_subscriptions
            where company_id = @company_id
            order by created_at desc, id desc;
            """);
        command.Parameters.Add(Text("company_id", companyId));

        var rows = new List<WebhookSubscriptionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(MapSubscription(reader));
        }

        return rows;
    }

    public async Task<WebhookSubscriptionRecord?> GetSubscriptionAsync(
        string companyId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {SubscriptionColumns}
            from platform_webhook_subscriptions
            where company_id = @company_id and id = @id
            limit 1;
            """);
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Uuid("id", id));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapSubscription(reader) : null;
    }

    public async Task<WebhookSubscriptionWriteOutcome> CreateSubscriptionAsync(
        string companyId,
        string? actorUserId,
        WebhookSubscriptionCommand command,
        CancellationToken cancellationToken = default)
    {
        var secret = WebhookSubscriptionWorkflow.GenerateSecret();
        var encrypted = _protector.Protect(secret);
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            WebhookSubscriptionRecord created;
            await using (var insert = Command(
                connection,
                transaction,
                $"""
                insert into platform_webhook_subscriptions
                  (company_id, name, target_url, event_types, secret_encrypted, is_active, description, created_by_user_id, updated_by_user_id)
                values
                  (@company_id, @name, @target_url, @event_types, @secret_encrypted, @is_active, @description, @actor, @actor)
                returning {SubscriptionColumns};
                """))
            {
                AddSubscriptionParameters(insert, companyId, command, encrypted, actorUserId);
                await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new InvalidOperationException("Webhook subscription insert returned no row.");
                }

                created = MapSubscription(reader);
            }

            await InsertAuditAsync(
                connection,
                transaction,
                companyId,
                actorUserId,
                "webhook_subscription",
                created.Id.ToString("D"),
                "webhook.subscription.created",
                new { subscriptionId = created.Id, name = created.Name, targetUrl = created.TargetUrl, eventTypes = created.EventTypes, isActive = created.IsActive },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return new WebhookSubscriptionWriteOutcome(
                WebhookSubscriptionWriteStatus.Ok,
                created,
                secret,
                null);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            await transaction.RollbackAsync(cancellationToken);
            return new WebhookSubscriptionWriteOutcome(
                WebhookSubscriptionWriteStatus.DuplicateName,
                null,
                null,
                "A subscription with this name already exists in the active company.");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<WebhookSubscriptionWriteOutcome> UpdateSubscriptionAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        WebhookSubscriptionCommand command,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            WebhookSubscriptionRecord? existing = null;
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select {SubscriptionColumns}
                from platform_webhook_subscriptions
                where company_id = @company_id and id = @id
                for update;
                """))
            {
                select.Parameters.Add(Text("company_id", companyId));
                select.Parameters.Add(Uuid("id", id));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existing = MapSubscription(reader);
                }
            }

            if (existing is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new WebhookSubscriptionWriteOutcome(
                    WebhookSubscriptionWriteStatus.NotFound,
                    null,
                    null,
                    "Webhook subscription was not found in the active company.");
            }

            string? newSecret = command.RotateSecret ? WebhookSubscriptionWorkflow.GenerateSecret() : null;
            var encrypted = newSecret is null ? null : _protector.Protect(newSecret);
            WebhookSubscriptionRecord updated;
            await using (var update = Command(
                connection,
                transaction,
                $"""
                update platform_webhook_subscriptions
                   set name = @name,
                       target_url = @target_url,
                       event_types = @event_types,
                       is_active = @is_active,
                       description = @description,
                       secret_encrypted = coalesce(@secret_encrypted, secret_encrypted),
                       updated_at = now(),
                       updated_by_user_id = @actor
                 where company_id = @company_id and id = @id
                returning {SubscriptionColumns};
                """))
            {
                AddSubscriptionParameters(update, companyId, command, encrypted, actorUserId);
                update.Parameters.Add(Uuid("id", id));
                await using var reader = await update.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new WebhookSubscriptionWriteOutcome(
                        WebhookSubscriptionWriteStatus.NotFound,
                        null,
                        null,
                        "Webhook subscription was not found in the active company.");
                }

                updated = MapSubscription(reader);
            }

            await InsertAuditAsync(
                connection,
                transaction,
                companyId,
                actorUserId,
                "webhook_subscription",
                updated.Id.ToString("D"),
                "webhook.subscription.updated",
                new { subscriptionId = updated.Id, name = updated.Name, targetUrl = updated.TargetUrl, eventTypes = updated.EventTypes, isActive = updated.IsActive, secretRotated = newSecret is not null },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return new WebhookSubscriptionWriteOutcome(
                WebhookSubscriptionWriteStatus.Ok,
                updated,
                newSecret,
                null);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            await transaction.RollbackAsync(cancellationToken);
            return new WebhookSubscriptionWriteOutcome(
                WebhookSubscriptionWriteStatus.DuplicateName,
                null,
                null,
                "A subscription with this name already exists in the active company.");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<WebhookSubscriptionWriteOutcome> DeleteSubscriptionAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            WebhookSubscriptionRecord? existing = null;
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select {SubscriptionColumns}
                from platform_webhook_subscriptions
                where company_id = @company_id and id = @id
                for update;
                """))
            {
                select.Parameters.Add(Text("company_id", companyId));
                select.Parameters.Add(Uuid("id", id));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existing = MapSubscription(reader);
                }
            }

            if (existing is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new WebhookSubscriptionWriteOutcome(
                    WebhookSubscriptionWriteStatus.NotFound,
                    null,
                    null,
                    "Webhook subscription was not found in the active company.");
            }

            await using (var pending = Command(
                connection,
                transaction,
                """
                select count(*) from platform_webhook_deliveries
                where subscription_id = @id and status in ('pending', 'failed');
                """))
            {
                pending.Parameters.Add(Uuid("id", id));
                var count = Convert.ToInt64(await pending.ExecuteScalarAsync(cancellationToken));
                if (count > 0)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new WebhookSubscriptionWriteOutcome(
                        WebhookSubscriptionWriteStatus.HasPendingDeliveries,
                        existing,
                        null,
                        "This subscription has non-terminal deliveries. Deactivate it instead of deleting.");
                }
            }

            await using (var delete = Command(
                connection,
                transaction,
                "delete from platform_webhook_subscriptions where company_id = @company_id and id = @id;"))
            {
                delete.Parameters.Add(Text("company_id", companyId));
                delete.Parameters.Add(Uuid("id", id));
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertAuditAsync(
                connection,
                transaction,
                companyId,
                actorUserId,
                "webhook_subscription",
                id.ToString("D"),
                "webhook.subscription.deleted",
                new { subscriptionId = id, name = existing.Name, targetUrl = existing.TargetUrl },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return new WebhookSubscriptionWriteOutcome(
                WebhookSubscriptionWriteStatus.Ok,
                existing,
                null,
                null);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    // ------------------------------------------------------------------
    // Test / deliveries / retry
    // ------------------------------------------------------------------

    public async Task<Guid?> CreateTestDeliveryAsync(
        string companyId,
        Guid subscriptionId,
        string? actorUserId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            WebhookSubscriptionRecord? subscription = null;
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select {SubscriptionColumns}
                from platform_webhook_subscriptions
                where company_id = @company_id and id = @id
                for update;
                """))
            {
                select.Parameters.Add(Text("company_id", companyId));
                select.Parameters.Add(Uuid("id", subscriptionId));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    subscription = MapSubscription(reader);
                }
            }

            if (subscription is null || !subscription.IsActive)
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            var eventId = await WriteOutboxAsync(
                connection,
                transaction,
                companyId,
                WebhookEventCatalog.WebhookTest,
                JsonSerializer.SerializeToElement(new { subscriptionId, triggeredBy = actorUserId }, WireJson),
                cancellationToken);

            var deliveryId = Guid.NewGuid();
            await using (var insert = Command(
                connection,
                transaction,
                """
                insert into platform_webhook_deliveries
                  (id, company_id, subscription_id, event_id, event_type, status, next_attempt_at)
                values
                  (@id, @company_id, @subscription_id, @event_id, @event_type, 'pending', now());
                """))
            {
                insert.Parameters.Add(Uuid("id", deliveryId));
                insert.Parameters.Add(Text("company_id", companyId));
                insert.Parameters.Add(Uuid("subscription_id", subscriptionId));
                insert.Parameters.Add(Uuid("event_id", eventId));
                insert.Parameters.Add(Text("event_type", WebhookEventCatalog.WebhookTest));
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertAuditAsync(
                connection,
                transaction,
                companyId,
                actorUserId,
                "webhook_subscription",
                subscriptionId.ToString("D"),
                "webhook.subscription.tested",
                new { subscriptionId, deliveryId, eventType = WebhookEventCatalog.WebhookTest },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return deliveryId;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<WebhookDeliveryPage> ListDeliveriesAsync(
        string companyId,
        Guid subscriptionId,
        string? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToLowerInvariant();
        if (normalizedStatus is not null && !WebhookDeliveryStatuses.IsValid(normalizedStatus))
        {
            return new WebhookDeliveryPage([], 0);
        }

        var safePage = Math.Max(1, page);
        var safeSize = Math.Clamp(pageSize, 1, 100);
        var offset = (safePage - 1) * safeSize;

        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var count = Command(
            connection,
            null,
            """
            select count(*) from platform_webhook_deliveries
            where company_id = @company_id and subscription_id = @subscription_id
              and (@status is null or status = @status);
            """);
        count.Parameters.Add(Text("company_id", companyId));
        count.Parameters.Add(Uuid("subscription_id", subscriptionId));
        count.Parameters.Add(NullableText("status", normalizedStatus));
        var total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken));

        await using var select = Command(
            connection,
            null,
            $"""
            select {DeliveryColumns}
            from platform_webhook_deliveries
            where company_id = @company_id and subscription_id = @subscription_id
              and (@status is null or status = @status)
            order by created_at desc, id desc
            limit @limit offset @offset;
            """);
        select.Parameters.Add(Text("company_id", companyId));
        select.Parameters.Add(Uuid("subscription_id", subscriptionId));
        select.Parameters.Add(NullableText("status", normalizedStatus));
        select.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = safeSize });
        select.Parameters.Add(new NpgsqlParameter("offset", NpgsqlDbType.Integer) { Value = offset });

        var items = new List<WebhookDeliveryRecord>();
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(MapDelivery(reader));
        }

        return new WebhookDeliveryPage(items, total);
    }

    public async Task<WebhookRetryOutcome> RetryDeliveryAsync(
        string companyId,
        Guid deliveryId,
        string? actorUserId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            WebhookDeliveryRecord? existing = null;
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select {DeliveryColumns}
                from platform_webhook_deliveries
                where company_id = @company_id and id = @id
                for update;
                """))
            {
                select.Parameters.Add(Text("company_id", companyId));
                select.Parameters.Add(Uuid("id", deliveryId));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existing = MapDelivery(reader);
                }
            }

            if (existing is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new WebhookRetryOutcome(WebhookRetryStatus.NotFound, null, "Delivery was not found in the active company.");
            }

            if (existing.Status != WebhookDeliveryStatuses.DeadLetter)
            {
                await transaction.CommitAsync(cancellationToken);
                return new WebhookRetryOutcome(
                    WebhookRetryStatus.NotDeadLetter,
                    existing,
                    "Only dead-letter deliveries can be retried manually.");
            }

            WebhookDeliveryRecord retried;
            await using (var update = Command(
                connection,
                transaction,
                $"""
                update platform_webhook_deliveries
                   set status = 'pending',
                       attempts = 0,
                       next_attempt_at = now(),
                       last_status_code = null,
                       last_error = null,
                       response_excerpt = null,
                       completed_at = null
                 where company_id = @company_id and id = @id
                returning {DeliveryColumns};
                """))
            {
                update.Parameters.Add(Text("company_id", companyId));
                update.Parameters.Add(Uuid("id", deliveryId));
                await using var reader = await update.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new WebhookRetryOutcome(WebhookRetryStatus.NotFound, null, "Delivery was not found in the active company.");
                }

                retried = MapDelivery(reader);
            }

            await InsertAuditAsync(
                connection,
                transaction,
                companyId,
                actorUserId,
                "webhook_delivery",
                deliveryId.ToString("D"),
                "webhook.delivery.retried",
                new { deliveryId, subscriptionId = retried.SubscriptionId, eventType = retried.EventType },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return new WebhookRetryOutcome(WebhookRetryStatus.Ok, retried, null);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<WebhookDueDelivery>> ClaimDueDeliveriesAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var fanOut = Command(
                connection,
                transaction,
                """
                insert into platform_webhook_deliveries
                  (company_id, subscription_id, event_id, event_type, status, next_attempt_at)
                select o.company_id, s.id, o.id, o.event_type, 'pending', now()
                from platform_outbox_events o
                join platform_webhook_subscriptions s
                  on s.company_id = o.company_id
                 and s.is_active = true
                 and o.event_type = any(s.event_types)
                where o.created_at > now() - interval '90 days'
                  and not exists (
                    select 1 from platform_webhook_deliveries d
                    where d.subscription_id = s.id and d.event_id = o.id
                  )
                on conflict (subscription_id, event_id) do nothing;
                """))
            {
                await fanOut.ExecuteNonQueryAsync(cancellationToken);
            }

            var rows = new List<(WebhookDeliveryRecord Delivery, string TargetUrl, string SecretEncrypted, string Payload, DateTimeOffset OccurredAt)>();
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select d.id, d.company_id, d.subscription_id, d.event_id, d.event_type,
                       d.status, d.attempts, d.next_attempt_at, d.last_status_code,
                       d.last_error, d.response_excerpt, d.created_at, d.completed_at,
                       s.target_url, s.secret_encrypted, o.payload, o.occurred_at
                from platform_webhook_deliveries d
                join platform_webhook_subscriptions s on s.id = d.subscription_id
                join platform_outbox_events o on o.id = d.event_id
                where d.status in ('pending', 'failed')
                  and d.next_attempt_at <= now()
                order by d.next_attempt_at, d.id
                limit @limit
                for update of d skip locked;
                """))
            {
                select.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = Math.Clamp(limit, 1, 100) });
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var delivery = new WebhookDeliveryRecord(
                        reader.GetGuid(0),
                        reader.GetString(1).Trim(),
                        reader.GetGuid(2),
                        reader.GetGuid(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetInt32(6),
                        reader.GetFieldValue<DateTimeOffset>(7),
                        reader.IsDBNull(8) ? null : reader.GetInt32(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.GetFieldValue<DateTimeOffset>(11),
                        reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12));
                    rows.Add((
                        delivery,
                        reader.GetString(13),
                        reader.GetString(14),
                        reader.GetString(15),
                        reader.GetFieldValue<DateTimeOffset>(16)));
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return rows.Select(r => new WebhookDueDelivery(
                r.Delivery,
                r.TargetUrl,
                _protector.Unprotect(r.SecretEncrypted),
                JsonDocument.Parse(r.Payload).RootElement.Clone(),
                r.OccurredAt)).ToArray();
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task SaveDeliveryResultAsync(
        Guid deliveryId,
        WebhookDeliveryResult result,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var update = Command(
            connection,
            null,
            """
            update platform_webhook_deliveries
               set status = @status,
                   attempts = @attempts,
                   next_attempt_at = coalesce(@next_attempt_at, now()),
                   last_status_code = @last_status_code,
                   last_error = @last_error,
                   response_excerpt = @response_excerpt,
                   completed_at = @completed_at
             where id = @id;
            """);
        update.Parameters.Add(Text("status", result.Status));
        update.Parameters.Add(new NpgsqlParameter("attempts", NpgsqlDbType.Integer) { Value = result.Attempts });
        update.Parameters.Add(new NpgsqlParameter("next_attempt_at", NpgsqlDbType.TimestampTz)
        {
            Value = (object?)result.NextAttemptAt ?? DBNull.Value,
        });
        update.Parameters.Add(new NpgsqlParameter("last_status_code", NpgsqlDbType.Integer)
        {
            Value = (object?)result.LastStatusCode ?? DBNull.Value,
        });
        update.Parameters.Add(NullableText("last_error", result.LastError));
        update.Parameters.Add(NullableText("response_excerpt", result.ResponseExcerpt));
        update.Parameters.Add(new NpgsqlParameter("completed_at", NpgsqlDbType.TimestampTz)
        {
            Value = (object?)result.CompletedAt ?? DBNull.Value,
        });
        update.Parameters.Add(Uuid("id", deliveryId));
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static void AddSubscriptionParameters(
        NpgsqlCommand command,
        string companyId,
        WebhookSubscriptionCommand subscription,
        string? encryptedSecret,
        string? actorUserId)
    {
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Text("name", subscription.Name));
        command.Parameters.Add(Text("target_url", subscription.TargetUrl));
        command.Parameters.Add(new NpgsqlParameter("event_types", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = subscription.EventTypes,
        });
        command.Parameters.Add(NullableText("secret_encrypted", encryptedSecret));
        command.Parameters.Add(new NpgsqlParameter("is_active", NpgsqlDbType.Boolean) { Value = subscription.IsActive });
        command.Parameters.Add(Text("description", subscription.Description));
        command.Parameters.Add(NullableText("actor", actorUserId));
    }

    private WebhookSubscriptionRecord MapSubscription(NpgsqlDataReader reader)
    {
        var secretEncrypted = reader.GetString(5);
        string prefix;
        try
        {
            prefix = WebhookSubscriptionWorkflow.SecretPrefix(_protector.Unprotect(secretEncrypted));
        }
        catch
        {
            // Envelope unreadable (e.g. protection key rotated): never leak ciphertext.
            prefix = "whsec_••••";
        }

        return new WebhookSubscriptionRecord(
            reader.GetGuid(0),
            reader.GetString(1).Trim(),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetFieldValue<string[]>(4),
            reader.GetBoolean(6),
            reader.GetString(7),
            true,
            prefix,
            reader.GetFieldValue<DateTimeOffset>(8),
            ReadNullableTrimmed(reader, 9),
            reader.GetFieldValue<DateTimeOffset>(10),
            ReadNullableTrimmed(reader, 11));
    }

    private static WebhookDeliveryRecord MapDelivery(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1).Trim(),
        reader.GetGuid(2),
        reader.GetGuid(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetInt32(6),
        reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetFieldValue<DateTimeOffset>(11),
        reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12));

    private static string? ReadNullableTrimmed(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal).Trim();

    private static async Task InsertAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string companyId,
        string? actorUserId,
        string entityType,
        string entityId,
        string action,
        object payload,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            insert into audit_logs (id, company_id, actor_type, actor_id, entity_type, entity_id, action, payload)
            values (@id, @company_id, @actor_type, @actor_id, @entity_type, @entity_id, @action, @payload::jsonb);
            """);
        command.Parameters.Add(Uuid("id", Guid.NewGuid()));
        command.Parameters.Add(Text("company_id", companyId));
        command.Parameters.Add(Text("actor_type", actorUserId is null ? "system" : "user"));
        command.Parameters.Add(NullableText("actor_id", actorUserId));
        command.Parameters.Add(Text("entity_type", entityType));
        command.Parameters.Add(Text("entity_id", entityId));
        command.Parameters.Add(Text("action", action));
        command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(payload, WireJson),
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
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

    private static NpgsqlParameter Text(string name, string value) =>
        new(name, NpgsqlDbType.Text) { Value = value };

    private static NpgsqlParameter NullableText(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter Uuid(string name, Guid value) =>
        new(name, NpgsqlDbType.Uuid) { Value = value };
}

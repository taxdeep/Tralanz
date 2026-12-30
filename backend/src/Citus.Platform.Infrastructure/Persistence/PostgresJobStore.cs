using System.Text.Json;
using Citus.Platform.Core.Jobs;
using Npgsql;
using NpgsqlTypes;
using SharedKernel.Persistence;

namespace Citus.Platform.Infrastructure.Persistence;

/// <summary>
/// PostgreSQL persistence for the P2.2 job center, backed by the additive
/// <c>2026-12-30-job-center.sql</c> migration (tables <c>platform_jobs</c> and
/// <c>platform_job_events</c>). Company-facing methods always filter on an
/// explicit <c>company_id</c>; worker-facing methods rely on the platform
/// connection's tenant bypass and row locking (<c>for update skip locked</c>)
/// so concurrent workers never claim the same job.
/// </summary>
public sealed class PostgresJobStore : IJobStore, IJobQueueStore
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private const string JobColumnList =
        "id, company_id, job_type, display_name, status, progress, payload, result, " +
        "error_message, attempts, max_attempts, idempotency_key, priority, available_at, " +
        "cancel_requested, lease_expires_at, created_by_user_id, created_at, started_at, completed_at";

    private const string EventColumnList =
        "id, job_id, company_id, level, message, data, created_at";

    private readonly PlatformPostgresConnectionFactory _connections;

    public PostgresJobStore(PlatformPostgresConnectionFactory connections)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    // ------------------------------------------------------------------
    // Company-facing API surface (IJobStore)
    // ------------------------------------------------------------------

    public async Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var actor = NormalizeUserId(request.CreatedByUserId);

        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PlatformJobRecord? inserted = null;
            await using (var insert = Command(
                connection,
                transaction,
                $"""
                insert into platform_jobs
                  (company_id, job_type, display_name, status, progress, payload, attempts, max_attempts,
                   idempotency_key, priority, available_at, created_by_user_id)
                values
                  (@company_id, @job_type, @display_name, 'queued', 0, @payload::jsonb, 0, @max_attempts,
                   @idempotency_key, @priority, now(), @created_by_user_id)
                on conflict (company_id, job_type, idempotency_key) where idempotency_key is not null
                do nothing
                returning {JobColumnList};
                """))
            {
                insert.Parameters.Add(NullableText("company_id", request.CompanyId));
                insert.Parameters.Add(new NpgsqlParameter("job_type", NpgsqlDbType.Text) { Value = request.JobType });
                insert.Parameters.Add(new NpgsqlParameter("display_name", NpgsqlDbType.Text) { Value = request.DisplayName ?? string.Empty });
                insert.Parameters.Add(JsonParameter("payload", request.Payload));
                insert.Parameters.Add(new NpgsqlParameter("max_attempts", NpgsqlDbType.Integer) { Value = request.MaxAttempts });
                insert.Parameters.Add(NullableText("idempotency_key", request.IdempotencyKey));
                insert.Parameters.Add(new NpgsqlParameter("priority", NpgsqlDbType.Integer) { Value = request.Priority });
                insert.Parameters.Add(NullableText("created_by_user_id", actor));

                await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    inserted = MapJob(reader);
                }
            }

            if (inserted is null)
            {
                // Idempotent replay: same company + job type + key returns the existing job untouched.
                PlatformJobRecord? existing = null;
                await using (var select = Command(
                    connection,
                    transaction,
                    $"""
                    select {JobColumnList}
                    from platform_jobs
                    where company_id is not distinct from @company_id
                      and job_type = @job_type
                      and idempotency_key = @idempotency_key
                    limit 1;
                    """))
                {
                    select.Parameters.Add(NullableText("company_id", request.CompanyId));
                    select.Parameters.Add(new NpgsqlParameter("job_type", NpgsqlDbType.Text) { Value = request.JobType });
                    select.Parameters.Add(NullableText("idempotency_key", request.IdempotencyKey));
                    await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        existing = MapJob(reader);
                    }
                }

                await transaction.CommitAsync(cancellationToken);
                return new JobEnqueueResult(
                    existing ?? throw new InvalidOperationException("Idempotent job replay could not find the existing row."),
                    Created: false);
            }

            await InsertEventAsync(
                connection,
                transaction,
                inserted.Id,
                JobEventLevels.Info,
                "Job queued",
                JsonSerializer.SerializeToElement(
                    new { jobType = inserted.JobType, priority = inserted.Priority },
                    WireJson),
                cancellationToken);
            await InsertAuditAsync(
                connection,
                transaction,
                inserted.CompanyId,
                actor,
                inserted.Id,
                "job.created",
                JsonSerializer.SerializeToElement(
                    new
                    {
                        jobId = inserted.Id,
                        jobType = inserted.JobType,
                        status = inserted.Status,
                        priority = inserted.Priority,
                        idempotencyKey = inserted.IdempotencyKey,
                        displayName = inserted.DisplayName,
                    },
                    WireJson),
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return new JobEnqueueResult(inserted, Created: true);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PlatformJobRecord?> GetAsync(string companyId, Guid jobId, CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            $"""
            select {JobColumnList}
            from platform_jobs
            where company_id = @company_id and id = @id
            limit 1;
            """);
        command.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
        command.Parameters.AddWithValue("id", jobId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapJob(reader) : null;
    }

    public async Task<JobPage> ListAsync(string companyId, JobListFilter filter, CancellationToken cancellationToken)
    {
        var pattern = string.IsNullOrWhiteSpace(filter.Query)
            ? null
            : ListPaging.ContainsPattern(filter.Query);

        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);

        int total;
        await using (var count = Command(
            connection,
            null,
            """
            select count(*)
            from platform_jobs
            where company_id = @company_id
              and (@status is null or status = @status)
              and (@pattern is null
                   or job_type ilike @pattern escape '\'
                   or display_name ilike @pattern escape '\'
                   or coalesce(error_message, '') ilike @pattern escape '\'
                   or id::text ilike @pattern escape '\');
            """))
        {
            count.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
            count.Parameters.Add(NullableText("status", filter.Status));
            count.Parameters.Add(NullableText("pattern", pattern));
            total = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken));
        }

        if (total == 0)
        {
            return new JobPage(Array.Empty<PlatformJobRecord>(), 0);
        }

        var items = new List<PlatformJobRecord>();
        await using (var query = Command(
            connection,
            null,
            $"""
            select {JobColumnList}
            from platform_jobs
            where company_id = @company_id
              and (@status is null or status = @status)
              and (@pattern is null
                   or job_type ilike @pattern escape '\'
                   or display_name ilike @pattern escape '\'
                   or coalesce(error_message, '') ilike @pattern escape '\'
                   or id::text ilike @pattern escape '\')
            order by created_at desc, id desc
            offset @offset limit @limit;
            """))
        {
            query.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
            query.Parameters.Add(NullableText("status", filter.Status));
            query.Parameters.Add(NullableText("pattern", pattern));
            query.Parameters.Add(new NpgsqlParameter("offset", NpgsqlDbType.Integer) { Value = Math.Max(0, filter.Offset) });
            query.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = Math.Clamp(filter.Limit, 1, JobWorkflow.MaxListLimit) });
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(MapJob(reader));
            }
        }

        return new JobPage(items, total);
    }

    public async Task<IReadOnlyList<PlatformJobEventRecord>?> ListEventsAsync(
        string companyId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);

        await using (var exists = Command(
            connection,
            null,
            "select 1 from platform_jobs where company_id = @company_id and id = @id limit 1;"))
        {
            exists.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
            exists.Parameters.AddWithValue("id", jobId);
            var found = await exists.ExecuteScalarAsync(cancellationToken);
            if (found is null or DBNull)
            {
                return null;
            }
        }

        var events = new List<PlatformJobEventRecord>();
        await using (var query = Command(
            connection,
            null,
            $"""
            select {EventColumnList}
            from platform_job_events
            where company_id = @company_id and job_id = @job_id
            order by id asc;
            """))
        {
            query.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
            query.Parameters.AddWithValue("job_id", jobId);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                events.Add(MapEvent(reader));
            }
        }

        return events;
    }

    public async Task<JobCancelOutcome> RequestCancelAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        var actor = NormalizeUserId(actorUserId);
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PlatformJobRecord? job;
            await using (var select = Command(
                connection,
                transaction,
                $"select {JobColumnList} from platform_jobs where company_id = @company_id and id = @id for update;"))
            {
                select.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
                select.Parameters.AddWithValue("id", jobId);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                job = await reader.ReadAsync(cancellationToken) ? MapJob(reader) : null;
            }

            if (job is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new JobCancelOutcome(JobCancelStatus.NotFound, null, "Job was not found in the active company.");
            }

            if (job.Status == JobStatuses.Cancelled)
            {
                await transaction.CommitAsync(cancellationToken);
                return new JobCancelOutcome(JobCancelStatus.Cancelled, job, null);
            }

            if (JobStatuses.IsTerminal(job.Status))
            {
                await transaction.CommitAsync(cancellationToken);
                return new JobCancelOutcome(
                    JobCancelStatus.NotCancellable,
                    job,
                    $"Job is already {job.Status} and cannot be cancelled.");
            }

            if (job.Status == JobStatuses.Queued)
            {
                var cancelled = await UpdateJobAsync(
                    connection,
                    transaction,
                    $"""
                    update platform_jobs
                    set status = 'cancelled', cancel_requested = true, completed_at = now()
                    where company_id = @company_id and id = @id and status = 'queued'
                    returning {JobColumnList};
                    """,
                    command =>
                    {
                        command.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
                        command.Parameters.AddWithValue("id", jobId);
                    },
                    cancellationToken);
                if (cancelled is not null)
                {
                    await InsertEventAsync(
                        connection,
                        transaction,
                        cancelled.Id,
                        JobEventLevels.Info,
                        "Job cancelled",
                        JsonSerializer.SerializeToElement(
                            new { requestedBy = actor, previousStatus = JobStatuses.Queued },
                            WireJson),
                        cancellationToken);
                    await InsertAuditAsync(
                        connection,
                        transaction,
                        companyId,
                        actor,
                        cancelled.Id,
                        "job.cancelled",
                        JsonSerializer.SerializeToElement(
                            new { jobId = cancelled.Id, jobType = cancelled.JobType, outcome = "cancelled" },
                            WireJson),
                        cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                return new JobCancelOutcome(
                    JobCancelStatus.Cancelled,
                    cancelled ?? job,
                    null,
                    Transitioned: cancelled is not null);
            }

            // Running job: flag the request; the worker observes it at its next poll
            // (or right after the handler returns) and moves the job to cancelled.
            if (!job.CancelRequested)
            {
                var flagged = await UpdateJobAsync(
                    connection,
                    transaction,
                    $"""
                    update platform_jobs
                    set cancel_requested = true
                    where company_id = @company_id and id = @id and status = 'running'
                    returning {JobColumnList};
                    """,
                    command =>
                    {
                        command.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
                        command.Parameters.AddWithValue("id", jobId);
                    },
                    cancellationToken);
                if (flagged is not null)
                {
                    await InsertEventAsync(
                        connection,
                        transaction,
                        flagged.Id,
                        JobEventLevels.Info,
                        "Cancellation requested",
                        JsonSerializer.SerializeToElement(new { requestedBy = actor }, WireJson),
                        cancellationToken);
                    await InsertAuditAsync(
                        connection,
                        transaction,
                        companyId,
                        actor,
                        flagged.Id,
                        "job.cancelled",
                        JsonSerializer.SerializeToElement(
                            new { jobId = flagged.Id, jobType = flagged.JobType, outcome = "cancel_requested" },
                            WireJson),
                        cancellationToken);
                }

                job = flagged ?? job;
            }

            await transaction.CommitAsync(cancellationToken);
            return new JobCancelOutcome(JobCancelStatus.CancelRequested, job, null);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<JobRetryOutcome> RequestRetryAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        var actor = NormalizeUserId(actorUserId);
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PlatformJobRecord? job;
            await using (var select = Command(
                connection,
                transaction,
                $"select {JobColumnList} from platform_jobs where company_id = @company_id and id = @id for update;"))
            {
                select.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
                select.Parameters.AddWithValue("id", jobId);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                job = await reader.ReadAsync(cancellationToken) ? MapJob(reader) : null;
            }

            if (job is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new JobRetryOutcome(JobRetryStatus.NotFound, null, "Job was not found in the active company.");
            }

            if (!JobStatuses.IsRetryable(job.Status))
            {
                await transaction.CommitAsync(cancellationToken);
                return new JobRetryOutcome(
                    JobRetryStatus.NotRetryable,
                    job,
                    $"Only failed or cancelled jobs can be retried (job is {job.Status}).");
            }

            var requeued = await UpdateJobAsync(
                connection,
                transaction,
                $"""
                update platform_jobs
                set status = 'queued',
                    attempts = 0,
                    progress = 0,
                    cancel_requested = false,
                    available_at = now(),
                    started_at = null,
                    completed_at = null,
                    lease_expires_at = null,
                    error_message = null,
                    result = null
                where company_id = @company_id and id = @id
                returning {JobColumnList};
                """,
                command =>
                {
                    command.Parameters.Add(new NpgsqlParameter("company_id", NpgsqlDbType.Text) { Value = companyId });
                    command.Parameters.AddWithValue("id", jobId);
                },
                cancellationToken);

            if (requeued is not null)
            {
                await InsertEventAsync(
                    connection,
                    transaction,
                    requeued.Id,
                    JobEventLevels.Info,
                    "Job retried",
                    JsonSerializer.SerializeToElement(
                        new
                        {
                            retryOf = requeued.Id,
                            previousStatus = job.Status,
                            previousAttempts = job.Attempts,
                            retriedBy = actor,
                        },
                        WireJson),
                    cancellationToken);
                await InsertAuditAsync(
                    connection,
                    transaction,
                    companyId,
                    actor,
                    requeued.Id,
                    "job.retried",
                    JsonSerializer.SerializeToElement(
                        new
                        {
                            jobId = requeued.Id,
                            jobType = requeued.JobType,
                            previousStatus = job.Status,
                            previousAttempts = job.Attempts,
                        },
                        WireJson),
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new JobRetryOutcome(JobRetryStatus.Requeued, requeued ?? job, null);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    // ------------------------------------------------------------------
    // Worker-side surface (IJobQueueStore)
    // ------------------------------------------------------------------

    public async Task<PlatformJobRecord?> ClaimNextAsync(
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        // Scheduling comparisons use the database clock so workers on hosts
        // with slightly different clocks agree on when a job is due / leased.
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PlatformJobRecord? claimed = null;
            await using (var claim = Command(
                connection,
                transaction,
                $"""
                with next as (
                  select id
                  from platform_jobs
                  where status = 'queued' and available_at <= now()
                  order by priority asc, created_at asc, id asc
                  for update skip locked
                  limit 1
                )
                update platform_jobs j
                set status = 'running',
                    attempts = j.attempts + 1,
                    started_at = now(),
                    lease_expires_at = now() + @lease_interval,
                    progress = 0
                from next
                where j.id = next.id
                returning {PrefixedJobColumns("j")};
                """))
            {
                claim.Parameters.Add(new NpgsqlParameter("lease_interval", NpgsqlDbType.Interval)
                {
                    Value = leaseDuration,
                });
                await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    claimed = MapJob(reader);
                }
            }

            if (claimed is not null)
            {
                await InsertEventAsync(
                    connection,
                    transaction,
                    claimed.Id,
                    JobEventLevels.Info,
                    "Job started",
                    JsonSerializer.SerializeToElement(
                        new { attempt = claimed.Attempts, maxAttempts = claimed.MaxAttempts },
                        WireJson),
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return claimed;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> RenewLeaseAsync(
        Guid jobId,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            """
            update platform_jobs
            set lease_expires_at = @lease_expires_at
            where id = @id and status = 'running';
            """);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.Add(TimestampParameter("lease_expires_at", now + leaseDuration));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> IsCancelRequestedAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            "select cancel_requested from platform_jobs where id = @id limit 1;");
        command.Parameters.AddWithValue("id", jobId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool flag && flag;
    }

    public async Task<int> ReportProgressAsync(Guid jobId, int percent, CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            """
            update platform_jobs
            set progress = greatest(progress, least(@progress, 100))::smallint
            where id = @id and status = 'running'
            returning progress;
            """);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.Add(new NpgsqlParameter("progress", NpgsqlDbType.Integer) { Value = percent });
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is short applied ? applied : -1;
    }

    public async Task AddEventAsync(
        Guid jobId,
        string level,
        string message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var command = Command(
            connection,
            null,
            """
            insert into platform_job_events (job_id, company_id, level, message, data)
            select id, company_id, @level, @message, @data::jsonb
            from platform_jobs
            where id = @job_id;
            """);
        command.Parameters.AddWithValue("job_id", jobId);
        command.Parameters.Add(new NpgsqlParameter("level", NpgsqlDbType.Text) { Value = string.IsNullOrWhiteSpace(level) ? JobEventLevels.Info : level.Trim().ToLowerInvariant() });
        command.Parameters.Add(new NpgsqlParameter("message", NpgsqlDbType.Text) { Value = message });
        command.Parameters.Add(JsonParameter("data", data));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PlatformJobRecord?> MarkSucceededAsync(
        Guid jobId,
        JsonElement? result,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var updated = await UpdateJobAsync(
                connection,
                transaction,
                $"""
                update platform_jobs
                set status = 'succeeded',
                    progress = 100,
                    result = @result::jsonb,
                    error_message = null,
                    completed_at = now(),
                    lease_expires_at = null
                where id = @id and status = 'running'
                returning {JobColumnList};
                """,
                command =>
                {
                    command.Parameters.AddWithValue("id", jobId);
                    command.Parameters.Add(JsonParameter("result", result));
                },
                cancellationToken);

            if (updated is not null)
            {
                await InsertEventAsync(
                    connection,
                    transaction,
                    updated.Id,
                    JobEventLevels.Info,
                    "Job succeeded",
                    JsonSerializer.SerializeToElement(new { attempts = updated.Attempts }, WireJson),
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return updated;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PlatformJobRecord?> MarkFailedAsync(
        Guid jobId,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var updated = await UpdateJobAsync(
                connection,
                transaction,
                $"""
                update platform_jobs
                set status = 'failed',
                    error_message = @error_message,
                    completed_at = now(),
                    lease_expires_at = null
                where id = @id and status = 'running'
                returning {JobColumnList};
                """,
                command =>
                {
                    command.Parameters.AddWithValue("id", jobId);
                    command.Parameters.Add(new NpgsqlParameter("error_message", NpgsqlDbType.Text) { Value = errorMessage });
                },
                cancellationToken);

            if (updated is not null)
            {
                await InsertEventAsync(
                    connection,
                    transaction,
                    updated.Id,
                    JobEventLevels.Error,
                    "Job failed",
                    JsonSerializer.SerializeToElement(
                        new { attempts = updated.Attempts, errorMessage = updated.ErrorMessage },
                        WireJson),
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return updated;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PlatformJobRecord?> RescheduleAsync(
        Guid jobId,
        string errorMessage,
        DateTimeOffset availableAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var updated = await UpdateJobAsync(
                connection,
                transaction,
                $"""
                update platform_jobs
                set status = 'queued',
                    available_at = @available_at,
                    error_message = @error_message,
                    lease_expires_at = null
                where id = @id and status = 'running'
                returning {JobColumnList};
                """,
                command =>
                {
                    command.Parameters.AddWithValue("id", jobId);
                    command.Parameters.Add(TimestampParameter("available_at", availableAt));
                    command.Parameters.Add(new NpgsqlParameter("error_message", NpgsqlDbType.Text) { Value = errorMessage });
                },
                cancellationToken);

            if (updated is not null)
            {
                await InsertEventAsync(
                    connection,
                    transaction,
                    updated.Id,
                    JobEventLevels.Warning,
                    "Job rescheduled",
                    JsonSerializer.SerializeToElement(
                        new
                        {
                            attempts = updated.Attempts,
                            maxAttempts = updated.MaxAttempts,
                            availableAt = updated.AvailableAt,
                            errorMessage = updated.ErrorMessage,
                        },
                        WireJson),
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return updated;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PlatformJobRecord?> MarkCancelledAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var updated = await UpdateJobAsync(
                connection,
                transaction,
                $"""
                update platform_jobs
                set status = 'cancelled',
                    completed_at = now(),
                    lease_expires_at = null
                where id = @id and status = 'running'
                returning {JobColumnList};
                """,
                command => command.Parameters.AddWithValue("id", jobId),
                cancellationToken);

            if (updated is not null)
            {
                await InsertEventAsync(
                    connection,
                    transaction,
                    updated.Id,
                    JobEventLevels.Info,
                    "Job cancelled",
                    JsonSerializer.SerializeToElement(new { attempts = updated.Attempts }, WireJson),
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return updated;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<JobLeaseRecoveryResult> RecoverExpiredLeasesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var connection = await _connections.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var expired = new List<PlatformJobRecord>();
            await using (var select = Command(
                connection,
                transaction,
                $"""
                select {JobColumnList}
                from platform_jobs
                where status = 'running'
                  and lease_expires_at is not null
                  and lease_expires_at < @now
                order by lease_expires_at asc
                for update skip locked;
                """))
            {
                select.Parameters.Add(TimestampParameter("now", now));
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    expired.Add(MapJob(reader));
                }
            }

            var requeued = 0;
            var failed = new List<PlatformJobRecord>();
            foreach (var job in expired)
            {
                if (JobStateMachine.ShouldRetry(job.Attempts, job.MaxAttempts))
                {
                    var updated = await UpdateJobAsync(
                        connection,
                        transaction,
                        $"""
                        update platform_jobs
                        set status = 'queued',
                            available_at = now(),
                            lease_expires_at = null
                        where id = @id and status = 'running'
                        returning {JobColumnList};
                        """,
                        command =>
                        {
                            command.Parameters.AddWithValue("id", job.Id);
                        },
                        cancellationToken);
                    if (updated is not null)
                    {
                        requeued++;
                        await InsertEventAsync(
                            connection,
                            transaction,
                            updated.Id,
                            JobEventLevels.Warning,
                            "Lease expired; job requeued",
                            JsonSerializer.SerializeToElement(
                                new { attempts = updated.Attempts, maxAttempts = updated.MaxAttempts },
                                WireJson),
                            cancellationToken);
                    }
                }
                else
                {
                    const string leaseFailure = "Lease expired before the job completed.";
                    var updated = await UpdateJobAsync(
                        connection,
                        transaction,
                        $"""
                        update platform_jobs
                        set status = 'failed',
                            error_message = @error_message,
                            completed_at = @now,
                            lease_expires_at = null
                        where id = @id and status = 'running'
                        returning {JobColumnList};
                        """,
                        command =>
                        {
                            command.Parameters.AddWithValue("id", job.Id);
                            command.Parameters.Add(TimestampParameter("now", now));
                            command.Parameters.Add(new NpgsqlParameter("error_message", NpgsqlDbType.Text) { Value = leaseFailure });
                        },
                        cancellationToken);
                    if (updated is not null)
                    {
                        failed.Add(updated);
                        await InsertEventAsync(
                            connection,
                            transaction,
                            updated.Id,
                            JobEventLevels.Error,
                            "Job failed",
                            JsonSerializer.SerializeToElement(
                                new { attempts = updated.Attempts, reason = "lease_expired", errorMessage = leaseFailure },
                                WireJson),
                            cancellationToken);
                    }
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return new JobLeaseRecoveryResult(requeued, failed);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    // ------------------------------------------------------------------
    // Helpers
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

    private static string PrefixedJobColumns(string alias) =>
        string.Join(
            ", ",
            JobColumnList
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(column => $"{alias}.{column}"));

    private static async Task<PlatformJobRecord?> UpdateJobAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        Action<NpgsqlCommand> configure,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, sql);
        configure(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? MapJob(reader) : null;
    }

    private static async Task InsertEventAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid jobId,
        string level,
        string message,
        JsonElement data,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            insert into platform_job_events (job_id, company_id, level, message, data)
            select id, company_id, @level, @message, @data::jsonb
            from platform_jobs
            where id = @job_id;
            """);
        command.Parameters.AddWithValue("job_id", jobId);
        command.Parameters.Add(new NpgsqlParameter("level", NpgsqlDbType.Text) { Value = level });
        command.Parameters.Add(new NpgsqlParameter("message", NpgsqlDbType.Text) { Value = message });
        command.Parameters.Add(JsonParameter("data", data));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertAuditAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string? companyId,
        string? actorUserId,
        Guid jobId,
        string action,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            """
            insert into audit_logs (id, company_id, actor_type, actor_id, entity_type, entity_id, action, payload)
            values (@id, @company_id, @actor_type, @actor_id, 'job', @entity_id, @action, @payload::jsonb);
            """);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.Add(NullableText("company_id", companyId));
        command.Parameters.Add(new NpgsqlParameter("actor_type", NpgsqlDbType.Text) { Value = actorUserId is null ? "system" : "user" });
        command.Parameters.Add(NullableText("actor_id", actorUserId));
        command.Parameters.Add(new NpgsqlParameter("entity_id", NpgsqlDbType.Text) { Value = jobId.ToString("D") });
        command.Parameters.Add(new NpgsqlParameter("action", NpgsqlDbType.Text) { Value = action });
        command.Parameters.Add(JsonParameter("payload", payload));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PlatformJobRecord MapJob(NpgsqlDataReader reader)
    {
        var payloadText = reader.GetString(reader.GetOrdinal("payload"));
        var resultOrdinal = reader.GetOrdinal("result");
        JsonElement? result = reader.IsDBNull(resultOrdinal)
            ? null
            : ParseJson(reader.GetString(resultOrdinal));
        return new PlatformJobRecord(
            Id: reader.GetGuid(reader.GetOrdinal("id")),
            CompanyId: ReadNullableString(reader, "company_id"),
            JobType: reader.GetString(reader.GetOrdinal("job_type")),
            DisplayName: reader.GetString(reader.GetOrdinal("display_name")),
            Status: reader.GetString(reader.GetOrdinal("status")),
            Progress: reader.GetFieldValue<short>(reader.GetOrdinal("progress")),
            Payload: ParseJson(payloadText),
            Result: result,
            ErrorMessage: ReadNullableString(reader, "error_message"),
            Attempts: reader.GetInt32(reader.GetOrdinal("attempts")),
            MaxAttempts: reader.GetInt32(reader.GetOrdinal("max_attempts")),
            IdempotencyKey: ReadNullableString(reader, "idempotency_key"),
            Priority: reader.GetInt32(reader.GetOrdinal("priority")),
            AvailableAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("available_at")),
            CancelRequested: reader.GetBoolean(reader.GetOrdinal("cancel_requested")),
            LeaseExpiresAt: ReadNullableTimestamp(reader, "lease_expires_at"),
            CreatedByUserId: ReadNullableString(reader, "created_by_user_id"),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")),
            StartedAt: ReadNullableTimestamp(reader, "started_at"),
            CompletedAt: ReadNullableTimestamp(reader, "completed_at"));
    }

    private static PlatformJobEventRecord MapEvent(NpgsqlDataReader reader) =>
        new(
            Id: reader.GetInt64(reader.GetOrdinal("id")),
            JobId: reader.GetGuid(reader.GetOrdinal("job_id")),
            CompanyId: ReadNullableString(reader, "company_id"),
            Level: reader.GetString(reader.GetOrdinal("level")),
            Message: reader.GetString(reader.GetOrdinal("message")),
            Data: ParseJson(reader.GetString(reader.GetOrdinal("data"))),
            CreatedAt: reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at")));

    private static string? ReadNullableString(NpgsqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }

    private static DateTimeOffset? ReadNullableTimestamp(NpgsqlDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
    }

    private static JsonElement ParseJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static NpgsqlParameter NullableText(string name, string? value) =>
        new(name, NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(value) ? DBNull.Value : value,
        };

    private static NpgsqlParameter TimestampParameter(string name, DateTimeOffset value) =>
        new(name, NpgsqlDbType.TimestampTz) { Value = value };

    private static NpgsqlParameter JsonParameter(string name, JsonElement? value) =>
        new(name, NpgsqlDbType.Jsonb)
        {
            Value = value is null ? DBNull.Value : JsonSerializer.Serialize(value.Value, WireJson),
        };

    private static string? NormalizeUserId(string? userId) =>
        string.IsNullOrWhiteSpace(userId) ? null : userId.Trim();
}

using System.Text.Json;
using Citus.Platform.Core.Jobs;
using Citus.Platform.Infrastructure.Persistence;
using Npgsql;
using SharedKernel.Identity;
using Xunit;

namespace Citus.Accounting.IntegrationTests;

/// <summary>
/// DB-backed checks for the P2.2 job-center migration and PostgreSQL store /
/// worker engine. Each test runs inside a throwaway schema that mirrors the
/// real foreign keys (companies / users) and audit_logs shape, applies the real
/// additive migration twice, then exercises the store. Skipped entirely when
/// neither CITUS_POSTGRESQL_INTEGRATION_TEST_DB nor CITUS_ACCOUNTING_DB is set.
/// </summary>
public sealed class JobCenterPersistenceIntegrationTests
{
    private const string MigrationFile = "2026-12-30-job-center.sql";
    private static readonly CompanyId CompanyA = CompanyId.FromOrdinal(21);
    private static readonly CompanyId CompanyB = CompanyId.FromOrdinal(22);
    private static readonly UserId Actor = UserId.FromOrdinal(23);

    [Fact]
    public async Task Migration_IsIdempotentEnablesForcedRlsAndCreatesConstraintsAndIndexes()
    {
        await WithSchemaAsync(async scoped =>
        {
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();

            var tableState = new Dictionary<string, (bool Rls, bool Force)>();
            await using (var command = new NpgsqlCommand(
                """
                select c.relname, c.relrowsecurity, c.relforcerowsecurity
                from pg_class c
                join pg_namespace n on n.oid = c.relnamespace
                where n.nspname = current_schema()
                  and c.relname in ('platform_jobs', 'platform_job_events');
                """,
                connection))
            {
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    tableState[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetBoolean(2));
                }
            }

            Assert.Equal(2, tableState.Count);
            Assert.True(tableState["platform_jobs"].Rls);
            Assert.True(tableState["platform_jobs"].Force);
            Assert.True(tableState["platform_job_events"].Rls);
            Assert.True(tableState["platform_job_events"].Force);

            await using (var policy = new NpgsqlCommand(
                """
                select count(*)
                from pg_policies
                where schemaname = current_schema()
                  and tablename in ('platform_jobs', 'platform_job_events')
                  and policyname = 'tenant_isolation';
                """,
                connection))
            {
                Assert.Equal(2L, (long)(await policy.ExecuteScalarAsync())!);
            }

            await using (var indexes = new NpgsqlCommand(
                """
                select count(distinct indexname)
                from pg_indexes
                where schemaname = current_schema()
                  and indexname in (
                    'ux_platform_jobs_idempotency',
                    'ix_platform_jobs_claim',
                    'ix_platform_jobs_company_created',
                    'ix_platform_job_events_job');
                """,
                connection))
            {
                Assert.Equal(4L, (long)(await indexes.ExecuteScalarAsync())!);
            }

            await using (var sequence = new NpgsqlCommand(
                """
                select count(*)
                from pg_class c
                join pg_namespace n on n.oid = c.relnamespace
                where n.nspname = current_schema()
                  and c.relkind = 'S'
                  and c.relname = 'platform_job_events_id_seq';
                """,
                connection))
            {
                Assert.Equal(1L, (long)(await sequence.ExecuteScalarAsync())!);
            }

            // Status and progress checks.
            var badStatus = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                "insert into platform_jobs (job_type, status) values ('x', 'bogus');"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, badStatus.SqlState);
            var badProgress = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                "insert into platform_jobs (job_type, progress) values ('x', 101);"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, badProgress.SqlState);

            // Partial unique index: duplicate key rejected, NULL keys do not collide.
            await ExecuteAsync(
                connection,
                "insert into platform_jobs (company_id, job_type, idempotency_key) values (@c, 'dup.job', 'k');",
                ("c", CompanyA.Value));
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connection,
                "insert into platform_jobs (company_id, job_type, idempotency_key) values (@c, 'dup.job', 'k');",
                ("c", CompanyA.Value)));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            await ExecuteAsync(
                connection,
                "insert into platform_jobs (company_id, job_type, idempotency_key) values (@c, 'dup.job', null), (@c, 'dup.job', null);",
                ("c", CompanyA.Value));
        });
    }

    [Fact]
    public async Task Enqueue_DedupesByIdempotencyKey_WritesAuditAndScopesEverythingByCompany()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var first = await store.EnqueueAsync(
                NewRequest(
                    CompanyA.Value,
                    "webhook.test",
                    displayName: "Test webhook",
                    idempotencyKey: "k-1",
                    priority: 10,
                    payload: JsonSerializer.SerializeToElement(new { note = "first" })),
                CancellationToken.None);

            Assert.True(first.Created);
            Assert.Equal(CompanyA.Value, first.Job.CompanyId);
            Assert.Equal("webhook.test", first.Job.JobType);
            Assert.Equal("Test webhook", first.Job.DisplayName);
            Assert.Equal(JobStatuses.Queued, first.Job.Status);
            Assert.Equal(0, first.Job.Attempts);
            Assert.Equal(3, first.Job.MaxAttempts);
            Assert.Equal(10, first.Job.Priority);
            Assert.Equal("k-1", first.Job.IdempotencyKey);
            Assert.Equal("first", first.Job.Payload.GetProperty("note").GetString());
            Assert.Equal(Actor.Value, first.Job.CreatedByUserId);

            // Same company + job type + key replays the existing row untouched.
            var replay = await store.EnqueueAsync(
                NewRequest(
                    CompanyA.Value,
                    "webhook.test",
                    idempotencyKey: "k-1",
                    priority: 99,
                    payload: JsonSerializer.SerializeToElement(new { note = "second" })),
                CancellationToken.None);
            Assert.False(replay.Created);
            Assert.Equal(first.Job.Id, replay.Job.Id);
            Assert.Equal(10, replay.Job.Priority);
            Assert.Equal("first", replay.Job.Payload.GetProperty("note").GetString());

            // Same key, different job type or company -> distinct jobs.
            var otherType = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "import.commit", idempotencyKey: "k-1"),
                CancellationToken.None);
            Assert.True(otherType.Created);
            Assert.NotEqual(first.Job.Id, otherType.Job.Id);

            var otherCompany = await store.EnqueueAsync(
                NewRequest(CompanyB.Value, "webhook.test", idempotencyKey: "k-1"),
                CancellationToken.None);
            Assert.True(otherCompany.Created);
            Assert.NotEqual(first.Job.Id, otherCompany.Job.Id);

            // Company scoping on get / events / list.
            Assert.Null(await store.GetAsync(CompanyB.Value, first.Job.Id, CancellationToken.None));
            Assert.NotNull(await store.GetAsync(CompanyA.Value, first.Job.Id, CancellationToken.None));
            Assert.Null(await store.ListEventsAsync(CompanyB.Value, first.Job.Id, CancellationToken.None));

            var eventsA = await store.ListEventsAsync(CompanyA.Value, first.Job.Id, CancellationToken.None);
            var queuedEvent = Assert.Single(eventsA!);
            Assert.Equal("Job queued", queuedEvent.Message);
            Assert.Equal(JobEventLevels.Info, queuedEvent.Level);
            Assert.Equal(first.Job.Id, queuedEvent.JobId);
            Assert.Equal(CompanyA.Value, queuedEvent.CompanyId);

            var listB = await store.ListAsync(CompanyB.Value, new JobListFilter(null, null, 0, 25), CancellationToken.None);
            Assert.Equal(1, listB.Total);
            Assert.Equal(otherCompany.Job.Id, Assert.Single(listB.Items).Id);

            var listAQueuedWebhook = await store.ListAsync(
                CompanyA.Value,
                new JobListFilter("queued", "webhook", 0, 25),
                CancellationToken.None);
            Assert.Equal(1, listAQueuedWebhook.Total);
            Assert.Equal(first.Job.Id, listAQueuedWebhook.Items[0].Id);

            var listByDisplay = await store.ListAsync(
                CompanyA.Value,
                new JobListFilter(null, "test webhook", 0, 25),
                CancellationToken.None);
            Assert.Equal(1, listByDisplay.Total);

            var listByIdFragment = await store.ListAsync(
                CompanyA.Value,
                new JobListFilter(null, first.Job.Id.ToString("D")[..8], 0, 25),
                CancellationToken.None);
            Assert.Equal(1, listByIdFragment.Total);

            var paged = await store.ListAsync(CompanyA.Value, new JobListFilter(null, null, 1, 1), CancellationToken.None);
            Assert.Equal(2, paged.Total);
            Assert.Single(paged.Items);

            var noneFailed = await store.ListAsync(CompanyA.Value, new JobListFilter("failed", null, 0, 25), CancellationToken.None);
            Assert.Equal(0, noneFailed.Total);

            var audit = await ReadAuditAsync(scoped, CompanyA.Value, "job.created");
            Assert.Equal(2, audit.Count);
            var createdAudit = audit.Single(row => row.EntityId == first.Job.Id.ToString("D"));
            Assert.Equal("user", createdAudit.ActorType);
            Assert.Equal(Actor.Value!.Trim(), createdAudit.ActorId);
            Assert.Equal("job", createdAudit.EntityType);
            Assert.Equal("job.created", createdAudit.Action);
            using var payload = JsonDocument.Parse(createdAudit.Payload);
            Assert.Equal("webhook.test", payload.RootElement.GetProperty("jobType").GetString());
            Assert.Equal("queued", payload.RootElement.GetProperty("status").GetString());
            Assert.Equal(10, payload.RootElement.GetProperty("priority").GetInt32());
            Assert.Equal("k-1", payload.RootElement.GetProperty("idempotencyKey").GetString());
            Assert.Equal("Test webhook", payload.RootElement.GetProperty("displayName").GetString());
        });
    }

    [Fact]
    public async Task ConcurrentClaims_NeverClaimTheSameJobTwice()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var ids = new List<Guid>();
            for (var i = 0; i < 6; i++)
            {
                var created = await store.EnqueueAsync(
                    NewRequest(CompanyA.Value, "test.concurrent", priority: i),
                    CancellationToken.None);
                ids.Add(created.Job.Id);
            }

            async Task<Guid> ClaimOneAsync()
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < deadline)
                {
                    var job = await store.ClaimNextAsync(
                        DateTimeOffset.UtcNow,
                        TimeSpan.FromMinutes(1),
                        CancellationToken.None);
                    if (job is not null)
                    {
                        return job.Id;
                    }

                    await Task.Delay(15);
                }

                throw new TimeoutException("Timed out waiting to claim a job.");
            }

            var claimed = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ClaimOneAsync()));

            Assert.Equal(6, claimed.Distinct().Count());
            Assert.Equal(ids.OrderBy(id => id), claimed.OrderBy(id => id));

            foreach (var id in ids)
            {
                var job = await store.GetAsync(CompanyA.Value, id, CancellationToken.None);
                Assert.NotNull(job);
                Assert.Equal(JobStatuses.Running, job!.Status);
                Assert.Equal(1, job.Attempts);
                Assert.NotNull(job.StartedAt);
                Assert.NotNull(job.LeaseExpiresAt);
                var events = await store.ListEventsAsync(CompanyA.Value, id, CancellationToken.None);
                Assert.Contains(events!, e => e.Message == "Job started");
            }

            Assert.Null(await store.ClaimNextAsync(
                DateTimeOffset.UtcNow,
                TimeSpan.FromMinutes(1),
                CancellationToken.None));
        });
    }

    [Fact]
    public async Task WorkerEngine_SucceedsReschedulesWithBackoffAndFailsAtMaxAttempts()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var publisher = new RecordingPublisher();
            var handlers = new IJobHandler[]
            {
                new DelegateHandler("test.echo", async (context, cancellationToken) =>
                {
                    await context.ReportProgressAsync(50, "Halfway");
                    return JobResult.Success(JsonSerializer.SerializeToElement(new { echoed = true }));
                }),
                new DelegateHandler("test.flaky", (_, _) => Task.FromResult(JobResult.Failure("temporary glitch"))),
            };
            var options = new JobWorkerEngineOptions
            {
                LeaseDuration = TimeSpan.FromMinutes(1),
                HeartbeatInterval = TimeSpan.FromMilliseconds(200),
                CancellationPollInterval = TimeSpan.FromMilliseconds(50),
            };
            var clock = new FixedTimeProvider(DateTimeOffset.UtcNow);
            var engine = new JobWorkerEngine(store, new JobHandlerCatalog(handlers), publisher, options, clock);

            // Success path: progress + event + result + terminal event.
            var success = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.echo", payload: JsonSerializer.SerializeToElement(new { n = 1 })),
                CancellationToken.None);
            clock.Now = DateTimeOffset.UtcNow.AddSeconds(2);
            var run = await engine.ProcessNextAsync(CancellationToken.None);
            Assert.Equal(JobRunOutcome.Succeeded, run.Outcome);

            var succeeded = await store.GetAsync(CompanyA.Value, success.Job.Id, CancellationToken.None);
            Assert.NotNull(succeeded);
            Assert.Equal(JobStatuses.Succeeded, succeeded!.Status);
            Assert.Equal(100, succeeded.Progress);
            Assert.True(succeeded.Result!.Value.GetProperty("echoed").GetBoolean());
            Assert.NotNull(succeeded.StartedAt);
            Assert.NotNull(succeeded.CompletedAt);
            var successEvents = await store.ListEventsAsync(CompanyA.Value, success.Job.Id, CancellationToken.None);
            Assert.Contains(successEvents!, e => e.Message == "Halfway");
            Assert.Contains(successEvents!, e => e.Message == "Job succeeded");
            var publishedSuccess = Assert.Single(publisher.Published);
            Assert.Equal(JobEventTypes.Succeeded, publishedSuccess.EventType);
            Assert.Equal(CompanyA.Value, publishedSuccess.CompanyId);
            Assert.Equal(success.Job.Id.ToString("D"), publishedSuccess.Data.GetProperty("jobId").GetString());

            // Retryable failure -> queued with backoff; second attempt at maxAttempts -> failed.
            var flaky = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.flaky", maxAttempts: 2),
                CancellationToken.None);
            clock.Now = DateTimeOffset.UtcNow.AddSeconds(2);
            var firstAttempt = await engine.ProcessNextAsync(CancellationToken.None);
            Assert.Equal(JobRunOutcome.RetryScheduled, firstAttempt.Outcome);

            var afterFirst = await store.GetAsync(CompanyA.Value, flaky.Job.Id, CancellationToken.None);
            Assert.NotNull(afterFirst);
            Assert.Equal(JobStatuses.Queued, afterFirst!.Status);
            Assert.Equal(1, afterFirst.Attempts);
            Assert.Equal("temporary glitch", afterFirst.ErrorMessage);
            Assert.Null(afterFirst.LeaseExpiresAt);
            var expectedAvailableAt = clock.Now + TimeSpan.FromSeconds(15);
            Assert.True(
                Math.Abs((afterFirst.AvailableAt - expectedAvailableAt).TotalMilliseconds) < 50,
                $"available_at {afterFirst.AvailableAt:O} was not within 50ms of {expectedAvailableAt:O}.");
            var rescheduledEvents = await store.ListEventsAsync(CompanyA.Value, flaky.Job.Id, CancellationToken.None);
            Assert.Contains(rescheduledEvents!, e => e.Message == "Job rescheduled" && e.Level == JobEventLevels.Warning);
            Assert.Single(publisher.Published);

            // Not due yet -> idle.
            Assert.Equal(JobRunOutcome.Idle, (await engine.ProcessNextAsync(CancellationToken.None)).Outcome);

            // Force due, advance the fake clock past the backoff, run the final attempt.
            await ExecuteOnSchemaAsync(
                scoped,
                "update platform_jobs set available_at = now() - interval '1 second' where id = @id;",
                ("id", flaky.Job.Id));
            clock.Now = expectedAvailableAt.AddSeconds(5);
            var secondAttempt = await engine.ProcessNextAsync(CancellationToken.None);
            Assert.Equal(JobRunOutcome.Failed, secondAttempt.Outcome);

            var failed = await store.GetAsync(CompanyA.Value, flaky.Job.Id, CancellationToken.None);
            Assert.NotNull(failed);
            Assert.Equal(JobStatuses.Failed, failed!.Status);
            Assert.Equal(2, failed.Attempts);
            Assert.Equal("temporary glitch", failed.ErrorMessage);
            Assert.NotNull(failed.CompletedAt);
            var failedEvents = await store.ListEventsAsync(CompanyA.Value, flaky.Job.Id, CancellationToken.None);
            Assert.Contains(failedEvents!, e => e.Message == "Job failed" && e.Level == JobEventLevels.Error);
            Assert.Equal(2, publisher.Published.Count);
            Assert.Equal(JobEventTypes.Failed, publisher.Published[^1].EventType);
        });
    }

    [Fact]
    public async Task WorkerEngine_FailsPermanentAndUnknownJobTypesWithoutRetry()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var publisher = new RecordingPublisher();
            var handlers = new IJobHandler[]
            {
                new DelegateHandler("test.permanent", (_, _) => throw new JobPermanentException("invalid payload")),
            };
            var engine = new JobWorkerEngine(store, new JobHandlerCatalog(handlers), publisher);

            var permanent = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.permanent", maxAttempts: 3, priority: 1),
                CancellationToken.None);
            var unknown = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.unknown", maxAttempts: 3, priority: 2),
                CancellationToken.None);

            var first = await engine.ProcessNextAsync(CancellationToken.None);
            var second = await engine.ProcessNextAsync(CancellationToken.None);

            Assert.Equal(JobRunOutcome.Failed, first.Outcome);
            Assert.Equal(JobRunOutcome.Failed, second.Outcome);
            Assert.Contains("invalid payload", first.ErrorMessage);
            Assert.Contains("No handler is registered", second.ErrorMessage);

            var permanentJob = await store.GetAsync(CompanyA.Value, permanent.Job.Id, CancellationToken.None);
            Assert.Equal(JobStatuses.Failed, permanentJob!.Status);
            Assert.Equal(1, permanentJob.Attempts);
            Assert.Equal("invalid payload", permanentJob.ErrorMessage);

            var unknownJob = await store.GetAsync(CompanyA.Value, unknown.Job.Id, CancellationToken.None);
            Assert.Equal(JobStatuses.Failed, unknownJob!.Status);
            Assert.Equal(1, unknownJob.Attempts);
            Assert.Contains("test.unknown", unknownJob.ErrorMessage);

            Assert.Equal(2, publisher.Published.Count);
            Assert.All(publisher.Published, entry => Assert.Equal(JobEventTypes.Failed, entry.EventType));
        });
    }

    [Fact]
    public async Task WorkerEngine_ObservesCancellationRequest_AndCancelRetryGuardsHold()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var publisher = new RecordingPublisher();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handlers = new IJobHandler[]
            {
                new DelegateHandler("test.wait", async (context, cancellationToken) =>
                {
                    await context.EventAsync("waiting");
                    started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return JobResult.Success();
                }),
                new DelegateHandler("test.ok", (_, _) => Task.FromResult(JobResult.Success())),
            };
            var engine = new JobWorkerEngine(
                store,
                new JobHandlerCatalog(handlers),
                publisher,
                new JobWorkerEngineOptions
                {
                    LeaseDuration = TimeSpan.FromMinutes(1),
                    HeartbeatInterval = TimeSpan.FromMilliseconds(100),
                    CancellationPollInterval = TimeSpan.FromMilliseconds(30),
                });

            // Running job observes the cancellation request and ends cancelled.
            var running = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.wait", priority: 1),
                CancellationToken.None);
            var runTask = engine.ProcessNextAsync(CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var flag = await store.RequestCancelAsync(CompanyA.Value, running.Job.Id, Actor.Value, CancellationToken.None);
            Assert.Equal(JobCancelStatus.CancelRequested, flag.Status);
            Assert.True(flag.Job!.CancelRequested);

            var run = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(JobRunOutcome.Cancelled, run.Outcome);

            var cancelled = await store.GetAsync(CompanyA.Value, running.Job.Id, CancellationToken.None);
            Assert.Equal(JobStatuses.Cancelled, cancelled!.Status);
            Assert.True(cancelled.CancelRequested);
            Assert.NotNull(cancelled.CompletedAt);
            Assert.True(await store.IsCancelRequestedAsync(running.Job.Id, CancellationToken.None));
            var runningEvents = await store.ListEventsAsync(CompanyA.Value, running.Job.Id, CancellationToken.None);
            Assert.Contains(runningEvents!, e => e.Message == "Cancellation requested");
            Assert.Contains(runningEvents!, e => e.Message == "Job cancelled");
            var publishedCancelled = Assert.Single(publisher.Published);
            Assert.Equal(JobEventTypes.Cancelled, publishedCancelled.EventType);

            // Cancelling an already-cancelled job is idempotent: same terminal
            // result, no new transition, event or audit row.
            var cancelAgain = await store.RequestCancelAsync(CompanyA.Value, running.Job.Id, Actor.Value, CancellationToken.None);
            Assert.Equal(JobCancelStatus.Cancelled, cancelAgain.Status);
            Assert.False(cancelAgain.Transitioned);
            Assert.Single(publisher.Published);

            // Succeeded jobs can be neither cancelled nor retried.
            var completed = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.ok", priority: 1),
                CancellationToken.None);
            var completedRun = await engine.ProcessNextAsync(CancellationToken.None);
            Assert.Equal(JobRunOutcome.Succeeded, completedRun.Outcome);
            Assert.Equal(
                JobCancelStatus.NotCancellable,
                (await store.RequestCancelAsync(CompanyA.Value, completed.Job.Id, Actor.Value, CancellationToken.None)).Status);
            Assert.Equal(
                JobRetryStatus.NotRetryable,
                (await store.RequestRetryAsync(CompanyA.Value, completed.Job.Id, Actor.Value, CancellationToken.None)).Status);

            // Queued job cancels immediately and its audit/event entries are written once.
            var queued = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.queued", priority: 2),
                CancellationToken.None);
            var immediate = await store.RequestCancelAsync(CompanyA.Value, queued.Job.Id, Actor.Value, CancellationToken.None);
            Assert.Equal(JobCancelStatus.Cancelled, immediate.Status);
            var queuedAfterCancel = await store.GetAsync(CompanyA.Value, queued.Job.Id, CancellationToken.None);
            Assert.Equal(JobStatuses.Cancelled, queuedAfterCancel!.Status);
            Assert.True(queuedAfterCancel.CancelRequested);
            Assert.NotNull(queuedAfterCancel.CompletedAt);
            var queuedEvents = await store.ListEventsAsync(CompanyA.Value, queued.Job.Id, CancellationToken.None);
            Assert.Single(queuedEvents!, e => e.Message == "Job cancelled");
            Assert.Equal(
                JobCancelStatus.Cancelled,
                (await store.RequestCancelAsync(CompanyA.Value, queued.Job.Id, Actor.Value, CancellationToken.None)).Status);
            var queuedEventsAgain = await store.ListEventsAsync(CompanyA.Value, queued.Job.Id, CancellationToken.None);
            Assert.Single(queuedEventsAgain!, e => e.Message == "Job cancelled");

            // Retry re-queues a cancelled job; the event records retry_of and previous state.
            var retry = await store.RequestRetryAsync(CompanyA.Value, queued.Job.Id, Actor.Value, CancellationToken.None);
            Assert.Equal(JobRetryStatus.Requeued, retry.Status);
            var requeued = await store.GetAsync(CompanyA.Value, queued.Job.Id, CancellationToken.None);
            Assert.Equal(JobStatuses.Queued, requeued!.Status);
            Assert.Equal(0, requeued.Attempts);
            Assert.Equal(0, requeued.Progress);
            Assert.False(requeued.CancelRequested);
            Assert.Null(requeued.CompletedAt);
            Assert.Null(requeued.ErrorMessage);
            Assert.Null(requeued.Result);
            var retryEvents = await store.ListEventsAsync(CompanyA.Value, queued.Job.Id, CancellationToken.None);
            var retriedEvent = Assert.Single(retryEvents!, e => e.Message == "Job retried");
            Assert.Equal(queued.Job.Id.ToString("D"), retriedEvent.Data.GetProperty("retryOf").GetString());
            Assert.Equal("cancelled", retriedEvent.Data.GetProperty("previousStatus").GetString());
            Assert.Equal(0, retriedEvent.Data.GetProperty("previousAttempts").GetInt32());

            // Another company cannot cancel or retry.
            Assert.Equal(
                JobCancelStatus.NotFound,
                (await store.RequestCancelAsync(CompanyB.Value, queued.Job.Id, Actor.Value, CancellationToken.None)).Status);
            Assert.Equal(
                JobRetryStatus.NotFound,
                (await store.RequestRetryAsync(CompanyB.Value, queued.Job.Id, Actor.Value, CancellationToken.None)).Status);

            // Audit trail: one job.cancelled for the running job request, one for
            // the immediate queued cancel, and one job.retried; the idempotent
            // repeated cancel did not write an extra row.
            var cancelledAudit = await ReadAuditAsync(scoped, CompanyA.Value, "job.cancelled");
            Assert.Equal(2, cancelledAudit.Count);
            Assert.Contains(cancelledAudit, row =>
                row.EntityId == running.Job.Id.ToString("D") && row.Payload.Contains("cancel_requested"));
            Assert.Contains(cancelledAudit, row =>
                row.EntityId == queued.Job.Id.ToString("D") && row.Payload.Contains("\"cancelled\""));
            Assert.All(cancelledAudit, row =>
            {
                Assert.Equal("user", row.ActorType);
                Assert.Equal(Actor.Value!.Trim(), row.ActorId);
                Assert.Equal("job", row.EntityType);
            });

            var retriedAudit = await ReadAuditAsync(scoped, CompanyA.Value, "job.retried");
            var retryAuditRow = Assert.Single(retriedAudit);
            Assert.Equal(queued.Job.Id.ToString("D"), retryAuditRow.EntityId);
            using var retryPayload = JsonDocument.Parse(retryAuditRow.Payload);
            Assert.Equal("cancelled", retryPayload.RootElement.GetProperty("previousStatus").GetString());
            Assert.Equal(0, retryPayload.RootElement.GetProperty("previousAttempts").GetInt32());
        });
    }

    [Fact]
    public async Task LeaseRecovery_RequeuesOrFailsByAttempts_AndRenewExtendsTheLease()
    {
        await WithSchemaAsync(async scoped =>
        {
            var store = NewStore(scoped);
            var publisher = new RecordingPublisher();
            var engine = new JobWorkerEngine(
                store,
                new JobHandlerCatalog([]),
                publisher,
                new JobWorkerEngineOptions
                {
                    LeaseDuration = TimeSpan.FromMinutes(1),
                    HeartbeatInterval = TimeSpan.FromMilliseconds(100),
                    CancellationPollInterval = TimeSpan.FromMilliseconds(30),
                });

            var recoverable = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.lease", maxAttempts: 3, priority: 1),
                CancellationToken.None);
            var exhausted = await store.EnqueueAsync(
                NewRequest(CompanyA.Value, "test.lease", maxAttempts: 1, priority: 2),
                CancellationToken.None);

            var firstClaim = await store.ClaimNextAsync(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), CancellationToken.None);
            var secondClaim = await store.ClaimNextAsync(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.NotNull(firstClaim);
            Assert.NotNull(secondClaim);
            Assert.Equal(recoverable.Job.Id, firstClaim!.Id);
            Assert.Equal(exhausted.Job.Id, secondClaim!.Id);
            Assert.Equal(1, firstClaim.Attempts);
            Assert.Equal(1, secondClaim.Attempts);

            var originalLease = firstClaim.LeaseExpiresAt;
            Assert.True(await store.RenewLeaseAsync(
                firstClaim.Id,
                DateTimeOffset.UtcNow.AddMinutes(10),
                TimeSpan.FromMinutes(15),
                CancellationToken.None));
            var renewed = await store.GetAsync(CompanyA.Value, firstClaim.Id, CancellationToken.None);
            Assert.True(renewed!.LeaseExpiresAt > originalLease);

            await ExecuteOnSchemaAsync(
                scoped,
                "update platform_jobs set lease_expires_at = now() - interval '1 minute' where id = any(@ids);",
                ("ids", new[] { firstClaim.Id, secondClaim.Id }));

            var recovery = await engine.RecoverExpiredLeasesAsync();

            Assert.Equal(1, recovery.Requeued);
            var failedLease = Assert.Single(recovery.Failed);
            Assert.Equal(secondClaim.Id, failedLease.Id);
            Assert.Equal(JobStatuses.Failed, failedLease.Status);

            var requeued = await store.GetAsync(CompanyA.Value, firstClaim.Id, CancellationToken.None);
            Assert.Equal(JobStatuses.Queued, requeued!.Status);
            Assert.Null(requeued.LeaseExpiresAt);
            var requeuedEvents = await store.ListEventsAsync(CompanyA.Value, firstClaim.Id, CancellationToken.None);
            Assert.Contains(
                requeuedEvents!,
                e => e.Message == "Lease expired; job requeued" && e.Level == JobEventLevels.Warning);

            var exhaustedJob = await store.GetAsync(CompanyA.Value, secondClaim.Id, CancellationToken.None);
            Assert.Equal(JobStatuses.Failed, exhaustedJob!.Status);
            Assert.Null(exhaustedJob.LeaseExpiresAt);
            Assert.Contains("Lease expired", exhaustedJob.ErrorMessage);
            var failedEvents = await store.ListEventsAsync(CompanyA.Value, secondClaim.Id, CancellationToken.None);
            Assert.Contains(failedEvents!, e => e.Message == "Job failed" && e.Level == JobEventLevels.Error);

            var published = Assert.Single(publisher.Published);
            Assert.Equal(JobEventTypes.Failed, published.EventType);
            Assert.Equal(secondClaim.Id.ToString("D"), published.Data.GetProperty("jobId").GetString());

            // The requeued job is claimable again for its second attempt.
            var reclaimed = await store.ClaimNextAsync(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), CancellationToken.None);
            Assert.NotNull(reclaimed);
            Assert.Equal(firstClaim.Id, reclaimed!.Id);
            Assert.Equal(2, reclaimed.Attempts);
        });
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static PostgresJobStore NewStore(string connectionString) =>
        new(new PlatformPostgresConnectionFactory(connectionString));

    private static JobEnqueueRequest NewRequest(
        string companyId,
        string jobType,
        string? displayName = null,
        string? idempotencyKey = null,
        int priority = JobStateMachine.DefaultPriority,
        int maxAttempts = JobStateMachine.DefaultMaxAttempts,
        JsonElement? payload = null) =>
        new()
        {
            CompanyId = companyId,
            JobType = jobType,
            DisplayName = displayName ?? string.Empty,
            Payload = payload ?? JsonSerializer.SerializeToElement(new Dictionary<string, object?>()),
            IdempotencyKey = idempotencyKey,
            Priority = priority,
            MaxAttempts = maxAttempts,
            CreatedByUserId = Actor.Value,
        };

    private static async Task WithSchemaAsync(Func<string, Task> body)
    {
        var connectionString = GetConnectionString();
        if (connectionString is null)
        {
            return;
        }

        var schema = NewSchemaName();
        await using var admin = new NpgsqlConnection(connectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"create schema {schema};");
        try
        {
            var scoped = WithSearchPath(connectionString, schema);
            await PrepareAsync(scoped);
            await body(scoped);
        }
        finally
        {
            await ExecuteAsync(admin, $"drop schema if exists {schema} cascade;");
        }
    }

    private static async Task PrepareAsync(string schemaConnectionString)
    {
        await using var connection = new NpgsqlConnection(schemaConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, StubSchemaSql);
        await ExecuteAsync(
            connection,
            "insert into companies (id) values (@a), (@b);",
            ("a", CompanyA.Value),
            ("b", CompanyB.Value));
        await ExecuteAsync(connection, "insert into users (id) values (@actor);", ("actor", Actor.Value));
        var migration = ReadMigration(MigrationFile);
        // Two rounds: the second application must be a no-op.
        await ExecuteAsync(connection, migration);
        await ExecuteAsync(connection, migration);
    }

    private static Task ExecuteOnSchemaAsync(string schemaConnectionString, string sql, params (string Name, object Value)[] parameters)
    {
        return ExecuteOnSchemaCoreAsync();

        async Task ExecuteOnSchemaCoreAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, sql, parameters);
        }
    }

    private static async Task<List<(string ActorType, string ActorId, string EntityType, string EntityId, string Action, string Payload)>> ReadAuditAsync(
        string schemaConnectionString,
        string companyId,
        string action)
    {
        await using var connection = new NpgsqlConnection(schemaConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            select actor_type, actor_id, entity_type, entity_id, action, payload::text
            from audit_logs
            where company_id = @company_id and action = @action
            order by created_at asc, id asc;
            """,
            connection);
        command.Parameters.AddWithValue("company_id", companyId);
        command.Parameters.AddWithValue("action", action);
        var rows = new List<(string ActorType, string ActorId, string EntityType, string EntityId, string Action, string Payload)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((
                reader.GetString(0),
                reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
        }

        return rows;
    }

    private static string GetConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable("CITUS_POSTGRESQL_INTEGRATION_TEST_DB")
            ?? Environment.GetEnvironmentVariable("CITUS_ACCOUNTING_DB");
        return string.IsNullOrWhiteSpace(connectionString) ? null! : connectionString;
    }

    private static string NewSchemaName() => $"citus_jc_it_{Guid.NewGuid():N}"[..24];

    private static string WithSearchPath(string connectionString, string schema) =>
        new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    private static string ReadMigration(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "deploy", "migrations", name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }

        throw new FileNotFoundException($"Could not find migration {name}.");
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class DelegateHandler(
        string jobType,
        Func<JobContext, CancellationToken, Task<JobResult>> run) : IJobHandler
    {
        public string JobType { get; } = jobType;

        public Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            run(context, cancellationToken);
    }

    private sealed class RecordingPublisher : IPlatformEventPublisher
    {
        public List<(string EventType, string? CompanyId, JsonElement Data)> Published { get; } = new();

        public Task PublishAsync(
            string eventType,
            string? companyId,
            JsonElement data,
            CancellationToken cancellationToken = default)
        {
            Published.Add((eventType, companyId, data));
            return Task.CompletedTask;
        }
    }

    // Mirrors the contract of the real tables the migration and store touch:
    // FK targets (companies, users) and audit_logs (entity_id is text).
    private const string StubSchemaSql =
        """
        create table companies (id char(7) primary key);
        create table users (id char(7) primary key);
        create table audit_logs (
          id uuid primary key default gen_random_uuid(),
          company_id char(7) null,
          actor_type text not null,
          actor_id char(7) null,
          entity_type text not null,
          entity_id text not null,
          action text not null,
          payload jsonb not null default '{}'::jsonb,
          created_at timestamptz not null default now()
        );
        """;
}

using System.Text.Json;
using Citus.Platform.Core.Jobs;

namespace Tests.Platform.Jobs;

public sealed class JobContractsTests
{
    [Fact]
    public void JobResult_factories_set_expected_fields()
    {
        var payload = JsonSerializer.SerializeToElement(new { rows = 3 });
        var success = JobResult.Success(payload);
        Assert.True(success.Succeeded);
        Assert.Null(success.ErrorMessage);
        Assert.Equal(3, success.Result!.Value.GetProperty("rows").GetInt32());

        var failure = JobResult.Failure("  ");
        Assert.False(failure.Succeeded);
        Assert.Equal("Job handler reported a failure.", failure.ErrorMessage);
        Assert.Null(failure.Result);

        var explicitFailure = JobResult.Failure("temporary glitch");
        Assert.Equal("temporary glitch", explicitFailure.ErrorMessage);
    }

    [Fact]
    public async Task JobContext_clamps_progress_and_forwards_callbacks()
    {
        var progress = new List<(int Percent, string? Message)>();
        var events = new List<(string Level, string Message, JsonElement? Data)>();
        var context = new JobContext(
            Guid.NewGuid(),
            "  ",
            "report.export",
            JsonSerializer.SerializeToElement(new { id = 1 }),
            attempt: 2,
            maxAttempts: 3,
            idempotencyKey: "key-1",
            reportProgress: (percent, message, _) =>
            {
                progress.Add((percent, message));
                return Task.CompletedTask;
            },
            writeEvent: (level, message, data, _) =>
            {
                events.Add((level, message, data));
                return Task.CompletedTask;
            });

        Assert.Null(context.CompanyId);
        Assert.Equal("report.export", context.JobType);
        Assert.Equal(2, context.Attempt);
        Assert.Equal(3, context.MaxAttempts);
        Assert.Equal("key-1", context.IdempotencyKey);

        await context.ReportProgressAsync(150, "done");
        await context.ReportProgressAsync(-20);
        await context.EventAsync("  note  ", null, "  WARNING ");

        Assert.Equal(
            new (int Percent, string? Message)[] { (100, "done"), (0, null) },
            progress);
        var entry = Assert.Single(events);
        Assert.Equal("warning", entry.Level);
        Assert.Equal("note", entry.Message);
    }

    [Fact]
    public async Task JobContext_without_callbacks_is_a_no_op_and_rejects_blank_event_messages()
    {
        var context = new JobContext(
            Guid.NewGuid(),
            "C000001",
            "job.type",
            JsonSerializer.SerializeToElement(new { }),
            attempt: 1,
            maxAttempts: 1);

        await context.ReportProgressAsync(50, "ignored");
        await context.EventAsync("ignored");
        await Assert.ThrowsAsync<ArgumentException>(() => context.EventAsync("  "));
        Assert.Equal("C000001", context.CompanyId);
    }

    [Fact]
    public void Handler_catalog_registers_and_normalizes_lookups()
    {
        var handler = new DelegateHandler("Webhook.Test", (_, _) => Task.FromResult(JobResult.Success()));
        var catalog = new JobHandlerCatalog([handler]);

        Assert.Equal(["webhook.test"], catalog.JobTypes);
        Assert.True(catalog.IsRegistered("webhook.test"));
        Assert.True(catalog.IsRegistered(" WEBHOOK.TEST "));
        Assert.True(catalog.TryGetHandler("Webhook.Test", out var resolved));
        Assert.Same(handler, resolved);
        Assert.False(catalog.TryGetHandler("missing.job", out _));
        Assert.False(catalog.IsRegistered(null));
    }

    [Fact]
    public void Handler_catalog_rejects_duplicate_job_types()
    {
        var first = new DelegateHandler("import.commit", (_, _) => Task.FromResult(JobResult.Success()));
        var second = new DelegateHandler("IMPORT.COMMIT", (_, _) => Task.FromResult(JobResult.Success()));

        var exception = Assert.Throws<InvalidOperationException>(() => new JobHandlerCatalog([first, second]));
        Assert.Contains("Duplicate job handler registration", exception.Message);
        Assert.Contains("import.commit", exception.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1starts-with-digit")]
    [InlineData("has space")]
    [InlineData("bad/slash")]
    public void Handler_catalog_rejects_invalid_job_types(string jobType)
    {
        var handler = new DelegateHandler(jobType, (_, _) => Task.FromResult(JobResult.Success()));
        Assert.Throws<InvalidOperationException>(() => new JobHandlerCatalog([handler]));
    }

    [Fact]
    public void Handler_catalog_accepts_an_empty_registration()
    {
        var catalog = new JobHandlerCatalog([]);
        Assert.Empty(catalog.JobTypes);
        Assert.False(catalog.IsRegistered("anything"));
    }

    private sealed class DelegateHandler(
        string jobType,
        Func<JobContext, CancellationToken, Task<JobResult>> run) : IJobHandler
    {
        public string JobType { get; } = jobType;

        public Task<JobResult> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            run(context, cancellationToken);
    }
}

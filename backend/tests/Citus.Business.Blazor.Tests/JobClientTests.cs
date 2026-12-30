using System.Net;
using System.Text;
using System.Text.Json;
using Citus.Business.Blazor.Services;
using Citus.Ui.Shared.Business;
using Microsoft.Extensions.Logging.Abstractions;

namespace Citus.Business.Blazor.Tests;

public sealed class JobClientTests
{
    private const string QueuedJobJson =
        """
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "jobType": "import.commit",
          "displayName": "Import customers",
          "status": "queued",
          "progress": 0,
          "errorMessage": null,
          "attempts": 0,
          "maxAttempts": 3,
          "idempotencyKey": "batch-1",
          "priority": 100,
          "availableAt": "2026-12-30T10:00:00Z",
          "cancelRequested": false,
          "createdAt": "2026-12-30T09:59:00Z",
          "startedAt": null,
          "completedAt": null,
          "result": null
        }
        """;

    [Fact]
    public async Task ListPage_sends_filters_and_reads_x_total_count()
    {
        RecordingHandler? handler = null;
        using var httpClient = new HttpClient(handler = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"[{QueuedJobJson}]", Encoding.UTF8, "application/json"),
            };
            response.Headers.Add("X-Total-Count", "42");
            return response;
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new JobClient(httpClient, NullLogger<JobClient>.Instance);

        var page = await client.ListPageAsync(2, 25, "running", "import");

        Assert.Equal(42, page.Total);
        Assert.Equal(2, page.Page);
        var job = Assert.Single(page.Items);
        Assert.Equal("import.commit", job.JobType);
        Assert.Equal("Import customers", job.DisplayName);
        Assert.Equal(JobStatuses.Queued, job.Status);
        Assert.Equal(3, job.MaxAttempts);
        Assert.Equal("batch-1", job.IdempotencyKey);

        var uri = handler!.LastRequest!.RequestUri!.ToString();
        Assert.StartsWith("http://localhost/accounting/jobs?", uri);
        Assert.Contains("page=2", uri);
        Assert.Contains("pageSize=25", uri);
        Assert.Contains("status=running", uri);
        Assert.Contains("q=import", uri);
    }

    [Fact]
    public async Task ListPage_returns_empty_page_on_server_failure()
    {
        using var httpClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new JobClient(httpClient, NullLogger<JobClient>.Instance);

        var page = await client.ListPageAsync(3, 25);

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
        Assert.Equal(3, page.Page);
    }

    [Fact]
    public async Task ListEvents_parses_events_and_degrades_to_empty_on_failure()
    {
        const string eventsJson =
            """
            [
              {"id":1,"level":"info","message":"Job queued","data":{"jobType":"import.commit"},"createdAt":"2026-12-30T09:59:00Z"},
              {"id":2,"level":"error","message":"Job failed","data":{"errorMessage":"boom"},"createdAt":"2026-12-30T10:00:00Z"}
            ]
            """;
        RecordingHandler? handler = null;
        using var httpClient = new HttpClient(handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(eventsJson, Encoding.UTF8, "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new JobClient(httpClient, NullLogger<JobClient>.Instance);
        var jobId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var events = await client.ListEventsAsync(jobId);

        Assert.Equal(2, events.Count);
        Assert.Equal("Job queued", events[0].Message);
        Assert.Equal("error", events[1].Level);
        Assert.Equal("boom", events[1].Data!.Value.GetProperty("errorMessage").GetString());
        Assert.Equal($"http://localhost/accounting/jobs/{jobId:D}/events", handler!.LastRequest!.RequestUri!.ToString());

        using var failingClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)))
        { BaseAddress = new Uri("http://localhost/") };
        var failing = new JobClient(failingClient, NullLogger<JobClient>.Instance);
        Assert.Empty(await failing.ListEventsAsync(jobId));
    }

    [Fact]
    public async Task Cancel_maps_conflict_message_and_posts_to_cancel_endpoint()
    {
        RecordingHandler? handler = null;
        using var httpClient = new HttpClient(handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                """{"message":"Job is already succeeded and cannot be cancelled."}""",
                Encoding.UTF8,
                "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new JobClient(httpClient, NullLogger<JobClient>.Instance);
        var jobId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var outcome = await client.CancelAsync(jobId);

        Assert.False(outcome.Succeeded);
        Assert.Null(outcome.Job);
        Assert.Equal("Job is already succeeded and cannot be cancelled.", outcome.ErrorMessage);
        Assert.Equal(HttpMethod.Post, handler!.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/jobs/{jobId:D}/cancel", handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task Retry_returns_updated_job_and_falls_back_for_non_json_errors()
    {
        RecordingHandler? handler = null;
        using var httpClient = new HttpClient(handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(QueuedJobJson, Encoding.UTF8, "application/json"),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var client = new JobClient(httpClient, NullLogger<JobClient>.Instance);
        var jobId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var outcome = await client.RetryAsync(jobId);

        Assert.True(outcome.Succeeded);
        Assert.Null(outcome.ErrorMessage);
        Assert.Equal(JobStatuses.Queued, outcome.Job!.Status);
        Assert.Equal(HttpMethod.Post, handler!.LastRequest!.Method);
        Assert.Equal($"http://localhost/accounting/jobs/{jobId:D}/retry", handler.LastRequest.RequestUri!.ToString());

        using var failingClient = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(string.Empty),
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var failing = new JobClient(failingClient, NullLogger<JobClient>.Instance);
        var failed = await failing.RetryAsync(jobId);
        Assert.False(failed.Succeeded);
        Assert.Equal("Request failed with status code 409.", failed.ErrorMessage);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(respond(request));
        }
    }
}

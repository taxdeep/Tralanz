using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Bunit;
using Citus.Business.Blazor.Components.Features.Settings;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radzen;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// P2.2 Settings > Background Jobs page: status/search filters hit the list
/// endpoint, row actions call cancel/retry and reload, the events drawer loads
/// the job event log, and polling starts only while a queued/running row is
/// visible and stops once everything is terminal.
/// </summary>
public sealed class BackgroundJobsPageTests : BunitContext
{
    private const string RunningJobJson =
        """
        {
          "id": "11111111-1111-1111-1111-111111111111",
          "jobType": "import.commit",
          "displayName": "Import customers",
          "status": "running",
          "progress": 40,
          "errorMessage": null,
          "attempts": 1,
          "maxAttempts": 3,
          "priority": 100,
          "availableAt": "2026-12-30T10:00:00Z",
          "cancelRequested": false,
          "createdAt": "2026-12-30T09:59:00Z",
          "startedAt": "2026-12-30T10:00:00Z",
          "completedAt": null
        }
        """;

    private const string FailedJobJson =
        """
        {
          "id": "22222222-2222-2222-2222-222222222222",
          "jobType": "webhook.test",
          "displayName": "Test webhook",
          "status": "failed",
          "progress": 25,
          "errorMessage": "temporary glitch",
          "attempts": 3,
          "maxAttempts": 3,
          "priority": 100,
          "availableAt": "2026-12-30T09:00:00Z",
          "cancelRequested": false,
          "createdAt": "2026-12-30T09:00:00Z",
          "startedAt": "2026-12-30T09:00:01Z",
          "completedAt": "2026-12-30T09:00:05Z"
        }
        """;

    private const string SucceededJobJson =
        """
        {
          "id": "33333333-3333-3333-3333-333333333333",
          "jobType": "import.commit",
          "displayName": "Import customers",
          "status": "succeeded",
          "progress": 100,
          "errorMessage": null,
          "attempts": 1,
          "maxAttempts": 3,
          "priority": 100,
          "availableAt": "2026-12-30T10:00:00Z",
          "cancelRequested": false,
          "createdAt": "2026-12-30T09:59:00Z",
          "startedAt": "2026-12-30T10:00:00Z",
          "completedAt": "2026-12-30T10:00:02Z"
        }
        """;

    [Fact]
    public void Renders_rows_with_status_actions_and_progress()
    {
        var handler = new StubHandler(_ => JsonResponse($"[{RunningJobJson},{FailedJobJson}]", total: 2));
        RegisterServices(handler);

        var cut = Render<BackgroundJobsPage>(p => p
            .Add(x => x.PageSize, 25)
            .Add(x => x.PollInterval, TimeSpan.FromMinutes(5)));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Import customers", cut.Markup);
            Assert.Contains("Test webhook", cut.Markup);
        });

        Assert.Equal(6, cut.FindAll("select[data-citus-job-status-filter] option").Count); // All + 5 statuses
        Assert.Equal(2, cut.FindAll("table[data-citus-jobs-table] tbody tr").Count);
        Assert.Equal("1–2 of 2", cut.Find(".citus-pager__summary").TextContent.Trim());

        var runningRow = cut.Find("tr[data-citus-job-id='11111111-1111-1111-1111-111111111111']");
        Assert.Contains("Running", runningRow.TextContent);
        Assert.Contains("1 / 3", runningRow.TextContent);
        Assert.Equal("40", runningRow.QuerySelector(".citus-job-progress")!.GetAttribute("aria-valuenow"));
        Assert.Contains(runningRow.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Cancel");
        Assert.DoesNotContain(runningRow.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Retry");

        var failedRow = cut.Find("tr[data-citus-job-id='22222222-2222-2222-2222-222222222222']");
        Assert.Contains("Failed", failedRow.TextContent);
        Assert.Contains("temporary glitch", failedRow.TextContent);
        Assert.Contains(failedRow.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Retry");
        Assert.DoesNotContain(failedRow.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Cancel");
    }

    [Fact]
    public void Status_filter_and_search_request_server_with_query_parameters()
    {
        var requests = new ConcurrentQueue<string>();
        var handler = new StubHandler(request =>
        {
            requests.Enqueue(request.RequestUri!.PathAndQuery);
            return JsonResponse("[]", total: 0);
        });
        RegisterServices(handler);

        var cut = Render<BackgroundJobsPage>();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("/accounting/jobs?") && u.Contains("page=1")));

        cut.Find("select[data-citus-job-status-filter]").Change("failed");
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("status=failed") && u.Contains("page=1")));

        cut.Find("input[data-citus-list-search='jobs']").Change("import");
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, u => u.Contains("status=failed") && u.Contains("q=import") && u.Contains("page=1")));
    }

    [Fact]
    public void Cancel_and_retry_call_their_endpoints_and_reload_the_list()
    {
        var requests = new ConcurrentQueue<string>();
        var cancelled = false;
        var retried = false;
        var cancelledJobJson = RunningJobJson
            .Replace("\"running\"", "\"cancelled\"")
            .Replace("\"cancelRequested\": false", "\"cancelRequested\": true");
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Post && path.EndsWith("/cancel", StringComparison.Ordinal))
            {
                cancelled = true;
                return JsonResponse(cancelledJobJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/retry", StringComparison.Ordinal))
            {
                retried = true;
                return JsonResponse(SucceededJobJson);
            }

            if (retried)
            {
                return JsonResponse($"[{SucceededJobJson}]", total: 1);
            }

            return cancelled
                ? JsonResponse($"[{FailedJobJson},{cancelledJobJson}]", total: 2)
                : JsonResponse($"[{FailedJobJson},{RunningJobJson}]", total: 2);
        });
        RegisterServices(handler);

        var cut = Render<BackgroundJobsPage>(p => p
            .Add(x => x.PollInterval, TimeSpan.FromMinutes(5)));

        cut.WaitForAssertion(() => Assert.Contains("Import customers", cut.Markup));

        // Cancel the running job; the list reloads with the cancelled row.
        var runningRow = cut.Find("tr[data-citus-job-id='11111111-1111-1111-1111-111111111111']");
        runningRow.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Cancel").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, r => r.StartsWith("POST /accounting/jobs/11111111-1111-1111-1111-111111111111/cancel", StringComparison.Ordinal)));
        cut.WaitForAssertion(() =>
        {
            var row = cut.Find("tr[data-citus-job-id='11111111-1111-1111-1111-111111111111']");
            Assert.Contains("Cancelled", row.TextContent);
        });

        // Retry the failed job; the reloaded list shows the retried job.
        var failedRow = cut.Find("tr[data-citus-job-id='22222222-2222-2222-2222-222222222222']");
        failedRow.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Retry").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(requests, r => r.StartsWith("POST /accounting/jobs/22222222-2222-2222-2222-222222222222/retry", StringComparison.Ordinal)));
        cut.WaitForAssertion(() => Assert.Contains("Succeeded", cut.Markup));
    }

    [Fact]
    public void Events_button_opens_drawer_with_job_events()
    {
        var requests = new ConcurrentQueue<string>();
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue(path);
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                return JsonResponse(
                    """
                    [
                      {"id":1,"level":"info","message":"Job queued","data":{},"createdAt":"2026-12-30T09:59:00Z"},
                      {"id":2,"level":"warning","message":"Job rescheduled","data":{"attempts":1},"createdAt":"2026-12-30T10:00:00Z"}
                    ]
                    """);
            }

            return JsonResponse($"[{FailedJobJson}]", total: 1);
        });
        RegisterServices(handler);

        var cut = Render<BackgroundJobsPage>(p => p
            .Add(x => x.PollInterval, TimeSpan.FromMinutes(5)));
        cut.WaitForAssertion(() => Assert.Contains("Test webhook", cut.Markup));

        cut.Find("tr[data-citus-job-id='22222222-2222-2222-2222-222222222222'] button")
            .Click(); // first button in the row is "Events"
        cut.WaitForAssertion(() => Assert.Contains("Job rescheduled", cut.Markup));
        Assert.Contains("Job queued", cut.Markup);
        Assert.Contains("/accounting/jobs/22222222-2222-2222-2222-222222222222/events", requests);
    }

    [Fact]
    public async Task Polling_starts_for_active_jobs_and_stops_once_none_are_active()
    {
        var listCalls = 0;
        var jobFinished = false;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/accounting/jobs", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref listCalls);
                return Volatile.Read(ref jobFinished)
                    ? JsonResponse($"[{SucceededJobJson}]", total: 1)
                    : JsonResponse($"[{RunningJobJson}]", total: 1);
            }

            return JsonResponse("[]", total: 0);
        });
        RegisterServices(handler);

        var cut = Render<BackgroundJobsPage>(p => p
            .Add(x => x.PageSize, 25)
            .Add(x => x.PollInterval, TimeSpan.FromMilliseconds(40)));

        // Status names also appear in the filter dropdown, so wait for the rows themselves.
        cut.WaitForAssertion(
            () => Assert.NotEmpty(cut.FindAll("tr[data-citus-job-id='11111111-1111-1111-1111-111111111111']")),
            timeout: TimeSpan.FromSeconds(5));

        // Let the job finish on the server; polling should pick it up without user interaction.
        Volatile.Write(ref jobFinished, true);
        cut.WaitForAssertion(
            () => Assert.NotEmpty(cut.FindAll("tr[data-citus-job-id='33333333-3333-3333-3333-333333333333']")),
            timeout: TimeSpan.FromSeconds(5));
        Assert.True(Volatile.Read(ref listCalls) >= 2);

        var settled = Volatile.Read(ref listCalls);
        await Task.Delay(250);
        var after = Volatile.Read(ref listCalls);
        Assert.InRange(after, settled, settled + 1);
    }

    private void RegisterServices(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };

        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Jobs Tester",
                Email = "jobs@example.test",
                Username = "jobs",
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Jobs Co",
                BaseCurrencyCode = "USD",
                MultiCurrencyEnabled = false,
            },
        });

        Services.AddSingleton(shell);
        Services.AddSingleton(new JobClient(http, NullLogger<JobClient>.Instance));
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new CitusToastService(sp.GetRequiredService<NotificationService>()));
    }

    private static HttpResponseMessage JsonResponse(string json, int? total = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (total is not null)
        {
            response.Headers.Add("X-Total-Count", total.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

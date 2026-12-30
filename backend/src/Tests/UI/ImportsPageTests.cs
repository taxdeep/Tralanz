using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Citus.Ui.Shared.Business;
using Citus.Business.Blazor.Components.Features.Settings;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Services;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Radzen;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// P2.5 Settings &gt; Imports list page and the new-import wizard: batch
/// listing, review drawer with highlighted error rows and error CSV download,
/// step transitions (upload → mapping → validate → preview → commit → result),
/// polled async validation/commit and the 409 error summary on commit.
/// </summary>
public sealed class ImportsPageTests : BunitContext
{
    private const string BatchId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string JobId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

    private const string KindsJson =
        """
        [
          {
            "kind": "customers",
            "displayName": "Customers",
            "entityLabel": "Customer",
            "businessKeyFields": ["name"],
            "fields": [
              { "key": "name", "label": "Name", "required": true, "maxLength": 50, "format": "text", "helpText": null },
              { "key": "email", "label": "Email", "required": false, "maxLength": 254, "format": "email", "helpText": null }
            ]
          }
        ]
        """;

    private const string PendingRowsJson =
        """
        [
          {"rowNumber":1,"raw":{"Name":"Acme","Email":"a@b.co"},"normalized":{},"status":"pending","errors":[]},
          {"rowNumber":2,"raw":{"Name":"Bad","Email":"nope"},"normalized":{},"status":"pending","errors":[]}
        ]
        """;

    private const string ValidatedRowsJson =
        """
        [
          {"rowNumber":1,"raw":{"Name":"Acme","Email":"a@b.co"},"normalized":{"name":"Acme","email":"a@b.co"},"status":"valid","errors":[]},
          {"rowNumber":2,"raw":{"Name":"Bad","Email":"nope"},"normalized":{"name":"Bad","email":"nope"},"status":"invalid","errors":["Email must be a valid email address."]}
        ]
        """;

    private const string CompletedRowsJson =
        """
        [
          {"rowNumber":1,"raw":{"Name":"Acme","Email":"a@b.co"},"normalized":{"name":"Acme","email":"a@b.co"},"status":"imported","errors":[]},
          {"rowNumber":2,"raw":{"Name":"Bad","Email":"nope"},"normalized":{"name":"Bad","email":"nope"},"status":"skipped","errors":["Email must be a valid email address."]}
        ]
        """;

    private const string ErrorRowsJson =
        """
        [{"rowNumber":2,"errors":["Email must be a valid email address."]}]
        """;

    private const string Csv =
        "Name,Email\n" +
        "Acme,a@b.co\n" +
        "Bad,nope";

    public ImportsPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void Renders_batches_and_review_drawer_highlights_error_rows_and_downloads_errors_csv()
    {
        var listJson = $"[{BatchSummaryJson("validated", valid: 1, invalid: 1)}]";
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/accounting/imports/kinds", StringComparison.Ordinal))
            {
                return JsonResponse(KindsJson);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith($"/accounting/imports/{BatchId:D}", StringComparison.Ordinal))
            {
                return JsonResponse(DetailJson("validated", 1, 1, rowsJson: ValidatedRowsJson));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/errors.csv", StringComparison.Ordinal))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "Name,Email,error\r\nBad,nope,Email must be a valid email address.\r\n",
                        Encoding.UTF8,
                        "text/csv"),
                };
                response.Content.Headers.ContentDisposition =
                    new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
                    {
                        FileNameStar = "import-errors.csv",
                    };
                return response;
            }

            return JsonResponse(listJson);
        });
        RegisterServices(handler);

        var cut = Render<ImportsPage>();
        cut.WaitForAssertion(() => Assert.Contains("validated", cut.Markup));

        var row = cut.Find($"tr[data-citus-import-id='{BatchId}']");
        Assert.Equal("validated", row.GetAttribute("data-citus-import-status"));
        Assert.Contains("customers.csv", row.TextContent);
        Assert.Contains("Customers", row.TextContent);
        Assert.Contains("2 total · 1 valid · 1 invalid", row.TextContent);
        Assert.Contains(row.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Review");
        Assert.Contains(row.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Cancel");

        FindButton(cut, "Review").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("table[data-citus-import-preview-table]")));

        var validRow = cut.Find("tr[data-citus-import-row='1']");
        Assert.Equal("valid", validRow.GetAttribute("data-citus-import-row-status"));
        Assert.DoesNotContain("citus-import-row--error", validRow.GetAttribute("class") ?? string.Empty);

        var invalidRow = cut.Find("tr[data-citus-import-row='2']");
        Assert.Equal("invalid", invalidRow.GetAttribute("data-citus-import-row-status"));
        Assert.Contains("citus-import-row--error", invalidRow.GetAttribute("class") ?? string.Empty);
        Assert.Contains("Bad", invalidRow.TextContent);
        Assert.Contains("Email must be a valid email address.", invalidRow.TextContent);
        Assert.NotEmpty(cut.FindAll("ul[data-citus-import-errors] li[data-citus-import-error-row='2']"));

        var download = JSInterop.SetupVoid("citusDownloads.saveTextFile", _ => true);
        FindButton(cut, "Download errors CSV").Click();
        cut.WaitForAssertion(() => Assert.Single(download.Invocations));
        var invocation = download.Invocations.Single();
        Assert.Equal("import-errors.csv", invocation.Arguments[0]);
        Assert.Contains("Bad,nope,Email must be a valid email address.", (string)invocation.Arguments[1]!);
        Assert.Equal("text/csv;charset=utf-8", invocation.Arguments[2]);
    }

    [Fact]
    public void Cancel_posts_to_cancel_endpoint_and_refreshes_the_list()
    {
        var requests = new ConcurrentQueue<string>();
        var cancelled = false;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/kinds", StringComparison.Ordinal))
            {
                return JsonResponse(KindsJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/cancel", StringComparison.Ordinal))
            {
                cancelled = true;
                return JsonResponse(DetailJson("cancelled", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"));
            }

            return JsonResponse($"[{BatchSummaryJson(cancelled ? "cancelled" : "uploaded", valid: 0, invalid: 0)}]");
        });
        RegisterServices(handler);

        var cut = Render<ImportsPage>();
        cut.WaitForAssertion(() => Assert.Contains("Uploaded", cut.Markup));

        FindButton(cut, "Cancel").Click();

        cut.WaitForAssertion(() => Assert.Equal(
            "cancelled",
            cut.Find($"tr[data-citus-import-id='{BatchId}']").GetAttribute("data-citus-import-status")));
        Assert.Contains($"POST /accounting/imports/{BatchId:D}/cancel", requests);
    }

    [Fact]
    public void Polls_while_a_batch_is_committing_and_stops_after_completed()
    {
        var listCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/kinds", StringComparison.Ordinal))
            {
                return JsonResponse(KindsJson);
            }

            listCalls++;
            var status = listCalls >= 2 ? "completed" : "committing";
            return JsonResponse($"[{BatchSummaryJson(status, valid: 2, invalid: 0, imported: listCalls >= 2 ? 2 : 1)}]");
        });
        RegisterServices(handler);

        var cut = Render<ImportsPage>(parameters => parameters
            .Add(page => page.PollInterval, TimeSpan.FromMilliseconds(20)));

        cut.WaitForAssertion(() =>
            Assert.Equal(
                "completed",
                cut.Find($"tr[data-citus-import-id='{BatchId}']").GetAttribute("data-citus-import-status")));
        Assert.True(listCalls >= 2);
    }

    [Fact]
    public void Wizard_walks_upload_mapping_validation_preview_commit_and_polled_result()
    {
        var requests = new ConcurrentQueue<string>();
        var commitBody = string.Empty;
        string? commitIdempotencyKey = null;
        var completed = false;
        string? mapBody = null;
        var uploadBody = string.Empty;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue($"{request.Method} {path}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/accounting/imports/kinds", StringComparison.Ordinal))
            {
                return JsonResponse(KindsJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/accounting/imports", StringComparison.Ordinal))
            {
                uploadBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(
                    DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"),
                    HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/map", StringComparison.Ordinal))
            {
                mapBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse(DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/validate", StringComparison.Ordinal))
            {
                return JsonResponse(DetailJson("validated", 1, 1, rowsJson: ValidatedRowsJson));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/commit", StringComparison.Ordinal))
            {
                commitBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                commitIdempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                    ? values.FirstOrDefault()
                    : null;
                return JsonResponse(
                    DetailJson("committing", 1, 0, skipped: 1, jobId: Guid.Parse(JobId), rowsJson: ValidatedRowsJson, errorsJson: "[]"),
                    HttpStatusCode.Accepted);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith($"/accounting/imports/{BatchId:D}/errors.csv", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "Name,Email,error\r\nBad,nope,Email must be a valid email address.\r\n",
                        Encoding.UTF8,
                        "text/csv"),
                };
            }

            if (request.Method == HttpMethod.Get && path.EndsWith($"/accounting/imports/{BatchId:D}", StringComparison.Ordinal))
            {
                completed = true;
                return JsonResponse(
                    DetailJson("completed", 1, 0, imported: 1, skipped: 1, rowsJson: CompletedRowsJson));
            }

            return JsonResponse("{}", HttpStatusCode.NotFound);
        });
        RegisterServices(handler);

        var cut = Render<ImportWizardPage>(parameters => parameters
            .Add(page => page.PollInterval, TimeSpan.FromMilliseconds(20)));
        cut.WaitForAssertion(() => Assert.Contains("Upload &amp; continue", cut.Markup));
        Assert.Equal("current", cut.Find("li[data-citus-import-step='0']").GetAttribute("data-citus-import-step-state"));

        var fileInput = cut.FindComponent<InputFile>();
        fileInput.UploadFiles(InputFileContent.CreateFromText(Csv, "customers.csv", contentType: "text/csv"));
        cut.WaitForAssertion(() => Assert.Contains("customers.csv", cut.Markup));
        FindButton(cut, "Upload & continue").Click();

        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='1']").GetAttribute("data-citus-import-step-state")));
        Assert.Contains("customers.csv", uploadBody);
        Assert.Contains("name=kind", uploadBody);
        Assert.NotEmpty(cut.FindAll("select[data-citus-import-map-select='Name']"));
        Assert.NotEmpty(cut.FindAll("select[data-citus-import-map-select='Email']"));

        cut.Find("select[data-citus-import-map-select='Name']").Change("name");
        cut.Find("select[data-citus-import-map-select='Email']").Change("email");
        FindButton(cut, "Save mapping & continue").Click();

        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='2']").GetAttribute("data-citus-import-step-state")));
        Assert.Equal("name", JsonDocument.Parse(mapBody!).RootElement.GetProperty("Name").GetString());
        Assert.Equal("email", JsonDocument.Parse(mapBody!).RootElement.GetProperty("Email").GetString());

        FindButton(cut, "Validate").Click();

        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='3']").GetAttribute("data-citus-import-step-state")));
        var invalidRow = cut.Find("tr[data-citus-import-row='2']");
        Assert.Equal("invalid", invalidRow.GetAttribute("data-citus-import-row-status"));
        Assert.Contains("citus-import-row--error", invalidRow.GetAttribute("class") ?? string.Empty);
        Assert.Contains("Email must be a valid email address.", invalidRow.TextContent);
        Assert.NotEmpty(cut.FindAll("ul[data-citus-import-errors] li[data-citus-import-error-row='2']"));

        var download = JSInterop.SetupVoid("citusDownloads.saveTextFile", _ => true);
        FindButton(cut, "Download errors CSV").Click();
        cut.WaitForAssertion(() => Assert.Single(download.Invocations));

        FindButton(cut, "Continue to commit").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='4']").GetAttribute("data-citus-import-step-state")));
        Assert.NotEmpty(cut.FindAll("input[data-citus-import-skip-invalid='1']"));
        cut.Find("input[data-citus-import-skip-invalid='1']").Change(true);

        FindButton(cut, "Commit import").Click();

        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='5']").GetAttribute("data-citus-import-step-state")));
        Assert.True(JsonDocument.Parse(commitBody).RootElement.GetProperty("skipInvalid").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(commitIdempotencyKey));

        cut.WaitForAssertion(() =>
        {
            var badge = cut.Find("span[data-citus-import-result-status]");
            Assert.Equal("completed", badge.GetAttribute("data-citus-import-result-status"));
        });
        Assert.True(completed);
        Assert.Contains("Import completed: 1 imported, 1 skipped, 0 failed.", cut.Markup);
        Assert.Contains("2 rows · 1 imported · 1 skipped · 0 failed", cut.Markup);
        Assert.Contains($"POST /accounting/imports/{BatchId:D}/commit", requests);
    }

    [Fact]
    public void Wizard_shows_409_error_summary_when_committing_with_invalid_rows()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/accounting/imports/kinds", StringComparison.Ordinal))
            {
                return JsonResponse(KindsJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/accounting/imports", StringComparison.Ordinal))
            {
                return JsonResponse(
                    DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"),
                    HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/map", StringComparison.Ordinal))
            {
                return JsonResponse(DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/validate", StringComparison.Ordinal))
            {
                return JsonResponse(DetailJson("validated", 1, 1, rowsJson: ValidatedRowsJson));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/commit", StringComparison.Ordinal))
            {
                return JsonResponse(
                    """
                    {
                      "message": "Import batch has 1 invalid row(s). Fix them or commit with skipInvalid=true.",
                      "invalidCount": 1,
                      "errors": [
                        { "rowNumber": 2, "errors": ["Email must be a valid email address."] }
                      ]
                    }
                    """,
                    HttpStatusCode.Conflict);
            }

            return JsonResponse("{}", HttpStatusCode.NotFound);
        });
        RegisterServices(handler);

        var cut = Render<ImportWizardPage>(parameters => parameters
            .Add(page => page.PollInterval, TimeSpan.FromMilliseconds(20)));
        cut.WaitForAssertion(() => Assert.Contains("Upload &amp; continue", cut.Markup));

        DriveWizardToCommit(cut);

        FindButton(cut, "Commit import").Click();

        cut.WaitForAssertion(() => Assert.Contains(
            "Import batch has 1 invalid row(s). Fix them or commit with skipInvalid=true.",
            cut.Markup));
        Assert.Equal("current", cut.Find("li[data-citus-import-step='4']").GetAttribute("data-citus-import-step-state"));
        Assert.NotEmpty(cut.FindAll("ul[data-citus-import-error-rows] li[data-citus-import-error-row='2']"));
    }

    [Fact]
    public void Wizard_polls_async_validation_job_until_the_batch_is_validated()
    {
        var jobCalls = 0;
        var detailCalls = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/accounting/imports/kinds", StringComparison.Ordinal))
            {
                return JsonResponse(KindsJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/accounting/imports", StringComparison.Ordinal))
            {
                return JsonResponse(
                    DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"),
                    HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/map", StringComparison.Ordinal))
            {
                return JsonResponse(DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/validate", StringComparison.Ordinal))
            {
                return JsonResponse(
                    $"{{\"batchId\":\"{BatchId}\",\"jobId\":\"{JobId}\"}}",
                    HttpStatusCode.Accepted);
            }

            if (request.Method == HttpMethod.Get && path.Contains("/accounting/jobs/", StringComparison.Ordinal))
            {
                jobCalls++;
                var status = jobCalls >= 2 ? "succeeded" : "running";
                return JsonResponse($"{{\"id\":\"{JobId}\",\"jobType\":\"import.validate\",\"status\":\"{status}\",\"progress\":{(jobCalls >= 2 ? 100 : 40)}}}");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith($"/accounting/imports/{BatchId:D}", StringComparison.Ordinal))
            {
                detailCalls++;
                return detailCalls >= 2
                    ? JsonResponse(DetailJson("validated", 1, 1, rowsJson: ValidatedRowsJson))
                    : JsonResponse(DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"));
            }

            return JsonResponse("{}", HttpStatusCode.NotFound);
        });
        RegisterServices(handler);

        var cut = Render<ImportWizardPage>(parameters => parameters
            .Add(page => page.PollInterval, TimeSpan.FromMilliseconds(20)));
        cut.WaitForAssertion(() => Assert.Contains("Upload &amp; continue", cut.Markup));

        var fileInput = cut.FindComponent<InputFile>();
        fileInput.UploadFiles(InputFileContent.CreateFromText(Csv, "customers.csv", contentType: "text/csv"));
        cut.WaitForAssertion(() => Assert.Contains("customers.csv", cut.Markup));
        FindButton(cut, "Upload & continue").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='1']").GetAttribute("data-citus-import-step-state")));

        cut.Find("select[data-citus-import-map-select='Name']").Change("name");
        cut.Find("select[data-citus-import-map-select='Email']").Change("email");
        FindButton(cut, "Save mapping & continue").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='2']").GetAttribute("data-citus-import-step-state")));

        FindButton(cut, "Validate").Click();

        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='3']").GetAttribute("data-citus-import-step-state")));
        Assert.True(jobCalls >= 2);
        Assert.True(detailCalls >= 2);
    }

    [Fact]
    public void Wizard_result_shows_partial_import_notice_when_cancelled()
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/accounting/imports/kinds", StringComparison.Ordinal))
            {
                return JsonResponse(KindsJson);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/accounting/imports", StringComparison.Ordinal))
            {
                return JsonResponse(
                    DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"),
                    HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/map", StringComparison.Ordinal))
            {
                return JsonResponse(DetailJson("uploaded", 0, 0, rowsJson: PendingRowsJson, errorsJson: "[]"));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/validate", StringComparison.Ordinal))
            {
                return JsonResponse(DetailJson("validated", 2, 0, rowsJson: ValidatedRowsJson, errorsJson: "[]"));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/commit", StringComparison.Ordinal))
            {
                return JsonResponse(
                    DetailJson("committing", 2, 0, jobId: Guid.Parse(JobId), rowsJson: ValidatedRowsJson, errorsJson: "[]"),
                    HttpStatusCode.Accepted);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith($"/accounting/imports/{BatchId:D}", StringComparison.Ordinal))
            {
                return JsonResponse(
                    DetailJson("cancelled", 2, 0, imported: 1, rowsJson: ValidatedRowsJson, errorsJson: "[]"));
            }

            return JsonResponse("{}", HttpStatusCode.NotFound);
        });
        RegisterServices(handler);

        var cut = Render<ImportWizardPage>(parameters => parameters
            .Add(page => page.PollInterval, TimeSpan.FromMilliseconds(20)));
        cut.WaitForAssertion(() => Assert.Contains("Upload &amp; continue", cut.Markup));

        DriveWizardToCommit(cut);
        FindButton(cut, "Commit import").Click();

        cut.WaitForAssertion(() =>
        {
            var badge = cut.Find("span[data-citus-import-result-status]");
            Assert.Equal("cancelled", badge.GetAttribute("data-citus-import-result-status"));
        });
        Assert.Contains("Import cancelled after importing 1 row(s). Already imported rows were kept.", cut.Markup);
    }

    private static void DriveWizardToCommit(IRenderedComponent<ImportWizardPage> cut)
    {
        var fileInput = cut.FindComponent<InputFile>();
        fileInput.UploadFiles(InputFileContent.CreateFromText(Csv, "customers.csv", contentType: "text/csv"));
        cut.WaitForAssertion(() => Assert.Contains("customers.csv", cut.Markup));
        FindButton(cut, "Upload & continue").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='1']").GetAttribute("data-citus-import-step-state")));

        cut.Find("select[data-citus-import-map-select='Name']").Change("name");
        cut.Find("select[data-citus-import-map-select='Email']").Change("email");
        FindButton(cut, "Save mapping & continue").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='2']").GetAttribute("data-citus-import-step-state")));

        FindButton(cut, "Validate").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='3']").GetAttribute("data-citus-import-step-state")));

        FindButton(cut, "Continue to commit").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("current", cut.Find("li[data-citus-import-step='4']").GetAttribute("data-citus-import-step-state")));
    }

    private static AngleSharp.Dom.IElement FindButton<TComponent>(IRenderedComponent<TComponent> cut, string text)
        where TComponent : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("button").First(button => button.TextContent.Trim() == text);

    private static string BatchSummaryJson(
        string status,
        int valid,
        int invalid,
        int imported = 0,
        int skipped = 0)
    {
        return $$"""
        {
          "id": "{{BatchId}}",
          "kind": "customers",
          "status": "{{status}}",
          "fileName": "customers.csv",
          "rowCount": 2,
          "validCount": {{valid}},
          "invalidCount": {{invalid}},
          "importedCount": {{imported}},
          "skippedCount": {{skipped}},
          "mapping": { "Name": "name" },
          "jobId": null,
          "createdByUserId": "U000001",
          "createdAt": "2026-12-30T10:00:00Z",
          "validatedAt": "2026-12-30T10:01:00Z",
          "completedAt": null,
          "summary": { "columns": ["Name", "Email"] }
        }
        """;
    }

    private static string DetailJson(
        string status,
        int valid,
        int invalid,
        int imported = 0,
        int skipped = 0,
        Guid? jobId = null,
        string rowsJson = PendingRowsJson,
        string errorsJson = ErrorRowsJson)
    {
        var jobJson = jobId is null ? "null" : $"\"{jobId:D}\"";
        return $$"""
        {
          "id": "{{BatchId}}",
          "kind": "customers",
          "status": "{{status}}",
          "fileName": "customers.csv",
          "rowCount": 2,
          "validCount": {{valid}},
          "invalidCount": {{invalid}},
          "importedCount": {{imported}},
          "skippedCount": {{skipped}},
          "mapping": { "Name": "name", "Email": "email" },
          "summary": { "columns": ["Name", "Email"] },
          "jobId": {{jobJson}},
          "createdByUserId": "U000001",
          "createdAt": "2026-12-30T10:00:00Z",
          "validatedAt": "2026-12-30T10:01:00Z",
          "completedAt": null,
          "columns": ["Name", "Email"],
          "rows": {{rowsJson}},
          "errors": {{errorsJson}}
        }
        """;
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
                DisplayName = "Imports Tester",
                Email = "imports@example.test",
                Username = "imports",
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Imports Co",
                BaseCurrencyCode = "USD",
                MultiCurrencyEnabled = false,
            },
        });

        Services.AddSingleton(shell);
        Services.AddSingleton(new ImportClient(http, NullLogger<ImportClient>.Instance));
        Services.AddSingleton(new JobClient(http, NullLogger<JobClient>.Instance));
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new CitusToastService(sp.GetRequiredService<NotificationService>()));
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

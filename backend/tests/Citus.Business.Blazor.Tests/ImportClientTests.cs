using System.Net;
using System.Text;
using System.Text.Json;
using Citus.Business.Blazor.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Citus.Business.Blazor.Tests;

/// <summary>P2.5 ImportClient: kinds, paging, multipart upload, map/validate/commit/cancel and error CSV.</summary>
public sealed class ImportClientTests
{
    private const string BatchId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

    private const string DetailJson =
        """
        {
          "id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
          "kind": "customers",
          "status": "validated",
          "fileName": "customers.csv",
          "rowCount": 2,
          "validCount": 1,
          "invalidCount": 1,
          "importedCount": 0,
          "skippedCount": 0,
          "mapping": { "Name": "name" },
          "summary": { "columns": ["Name", "Email"], "commitAttempt": 0 },
          "jobId": null,
          "createdByUserId": "U000001",
          "createdAt": "2026-12-30T10:00:00Z",
          "validatedAt": "2026-12-30T10:01:00Z",
          "completedAt": null,
          "columns": ["Name", "Email"],
          "rows": [
            {
              "rowNumber": 1,
              "raw": { "Name": "Acme", "Email": "billing@acme.test" },
              "normalized": { "name": "Acme", "email": "billing@acme.test" },
              "status": "valid",
              "errors": []
            },
            {
              "rowNumber": 2,
              "raw": { "Name": "Bad", "Email": "nope" },
              "normalized": { "name": "Bad", "email": "nope" },
              "status": "invalid",
              "errors": ["Email must be a valid email address."]
            }
          ],
          "errors": [
            { "rowNumber": 2, "errors": ["Email must be a valid email address."] }
          ]
        }
        """;

    [Fact]
    public async Task ListKindsAsync_reads_the_catalog_and_degrades_on_failure()
    {
        const string kindsJson =
            """
            [
              {
                "kind": "customers",
                "displayName": "Customers",
                "entityLabel": "Customer",
                "businessKeyFields": ["displayName"],
                "fields": [
                  { "key": "displayName", "label": "Display Name", "required": true, "maxLength": 200, "format": "text", "helpText": null },
                  { "key": "email", "label": "Email", "required": false, "maxLength": 254, "format": "email", "helpText": "Optional" }
                ]
              }
            ]
            """;
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, kindsJson));
        var kinds = await CreateClient(handler).ListKindsAsync();

        var kind = Assert.Single(kinds);
        Assert.Equal("customers", kind.Kind);
        Assert.Equal("Customers", kind.DisplayName);
        Assert.Equal("Customer", kind.EntityLabel);
        Assert.Equal(["displayName"], kind.BusinessKeyFields);
        Assert.Equal(2, kind.Fields.Count);
        Assert.True(kind.Fields[0].Required);
        Assert.Equal("email", kind.Fields[1].Format);
        Assert.Equal("Optional", kind.Fields[1].HelpText);
        Assert.Equal("http://localhost/accounting/imports/kinds", handler.LastRequest!.RequestUri!.ToString());

        var failing = CreateClient(new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError, "{}")));
        Assert.Empty(await failing.ListKindsAsync());
    }

    [Fact]
    public async Task ListPageAsync_sends_paging_and_reads_total_header()
    {
        const string listJson =
            """
            [
              {
                "id": "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                "kind": "customers",
                "status": "committing",
                "fileName": "customers.csv",
                "rowCount": 2,
                "validCount": 2,
                "invalidCount": 0,
                "importedCount": 1,
                "skippedCount": 0,
                "mapping": { "Name": "name" },
                "jobId": null,
                "createdByUserId": "U000001",
                "createdAt": "2026-12-30T10:00:00Z",
                "validatedAt": "2026-12-30T10:01:00Z",
                "completedAt": null,
                "summary": { "columns": ["Name"] }
              }
            ]
            """;
        var handler = new RecordingHandler(_ =>
        {
            var response = Json(HttpStatusCode.OK, listJson);
            response.Headers.Add("X-Total-Count", "12");
            return response;
        });

        var page = await CreateClient(handler).ListPageAsync(2, 5);

        var row = Assert.Single(page.Items);
        Assert.Equal("customers", row.Kind);
        Assert.Equal("committing", row.Status);
        Assert.Equal(1, row.ImportedCount);
        Assert.Equal("name", row.Mapping["Name"]);
        Assert.Equal(12, page.Total);
        Assert.Equal("http://localhost/accounting/imports?page=2&pageSize=5", handler.LastRequest!.RequestUri!.ToString());

        var failing = CreateClient(new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError, "{}")));
        var empty = await failing.ListPageAsync(1, 25);
        Assert.Empty(empty.Items);
        Assert.Equal(0, empty.Total);
    }

    [Fact]
    public async Task UploadAsync_posts_multipart_file_and_kind_and_surfaces_422_message()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created, DetailJson));
        var client = CreateClient(handler);

        var result = await client.UploadAsync("customers", "customers.csv", Encoding.UTF8.GetBytes("Name,Email\nAcme,billing@acme.test\n"));

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(201, result.StatusCode);
        Assert.Equal(Guid.Parse(BatchId), result.Detail!.Id);
        Assert.Equal(2, result.Detail.Rows.Count);
        Assert.Equal("invalid", result.Detail.Rows[1].Status);
        Assert.Equal(["Email must be a valid email address."], result.Detail.Rows[1].Errors);
        Assert.Equal("nope", result.Detail.Rows[1].Raw["Email"]);
        Assert.Equal(2, result.Detail.Errors[0].RowNumber);
        Assert.Equal("invalid", result.Detail.Rows[1].Status);

        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://localhost/accounting/imports", handler.LastRequest.RequestUri!.ToString());
        Assert.Contains("multipart/form-data", handler.LastRequest.Content!.Headers.ContentType!.MediaType);
        Assert.Contains("filename=customers.csv", handler.LastBody);
        Assert.Contains("name=kind", handler.LastBody);
        Assert.Contains("customers", handler.LastBody);
        Assert.Contains("Name,Email", handler.LastBody);

        var failing = CreateClient(new RecordingHandler(_ => Json(
            HttpStatusCode.UnprocessableEntity,
            """{"message":"CSV file must be UTF-8 encoded."}""")));
        var failed = await failing.UploadAsync("customers", "bad.csv", [0xFF]);
        Assert.False(failed.Succeeded);
        Assert.Equal(422, failed.StatusCode);
        Assert.Equal("CSV file must be UTF-8 encoded.", failed.ErrorMessage);
    }

    [Fact]
    public async Task GetAsync_and_MapAsync_read_detail_and_validation_errors()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, DetailJson));
        var client = CreateClient(handler);

        var loaded = await client.GetAsync(Guid.Parse(BatchId));
        Assert.True(loaded.Succeeded);
        Assert.Equal("customers.csv", loaded.Detail!.FileName);
        Assert.Equal(1, loaded.Detail.InvalidCount);
        Assert.Equal(["Name", "Email"], loaded.Detail.Columns);
        Assert.Equal("billing@acme.test", loaded.Detail.Rows[0].Normalized["email"]);
        Assert.Equal("http://localhost/accounting/imports/" + BatchId, handler.LastRequest!.RequestUri!.ToString());

        var mapped = await client.MapAsync(
            Guid.Parse(BatchId),
            new Dictionary<string, string> { ["Name"] = "name", ["Email"] = "email" });
        Assert.True(mapped.Succeeded);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://localhost/accounting/imports/" + BatchId + "/map", handler.LastRequest.RequestUri!.ToString());
        using var mapBody = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("name", mapBody.RootElement.GetProperty("Name").GetString());

        var invalid = CreateClient(new RecordingHandler(_ => Json(
            HttpStatusCode.UnprocessableEntity,
            """{"message":"Required field 'Name' is not mapped.","errors":["Required field 'Name' is not mapped.","CSV column 'Missing' does not exist in the uploaded file."]}""")));
        var rejected = await invalid.MapAsync(Guid.Parse(BatchId), new Dictionary<string, string> { ["Email"] = "email" });
        Assert.False(rejected.Succeeded);
        Assert.Equal(422, rejected.StatusCode);
        Assert.Equal("Required field 'Name' is not mapped.", rejected.ErrorMessage);
        Assert.Equal(2, rejected.Errors.Count);
    }

    [Fact]
    public async Task ValidateAsync_handles_sync_detail_queued_job_and_422_errors()
    {
        var sync = CreateClient(new RecordingHandler(_ => Json(HttpStatusCode.OK, DetailJson)));
        var syncResult = await sync.ValidateAsync(Guid.Parse(BatchId));
        Assert.True(syncResult.Succeeded);
        Assert.NotNull(syncResult.Detail);
        Assert.Null(syncResult.JobId);
        Assert.Equal(200, syncResult.StatusCode);

        var jobId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var queued = CreateClient(new RecordingHandler(_ => Json(
            HttpStatusCode.Accepted,
            $"{{\"batchId\":\"{BatchId}\",\"jobId\":\"{jobId:D}\"}}")));
        var queuedResult = await queued.ValidateAsync(Guid.Parse(BatchId));
        Assert.True(queuedResult.Succeeded);
        Assert.Null(queuedResult.Detail);
        Assert.Equal(jobId, queuedResult.JobId);
        Assert.Equal(202, queuedResult.StatusCode);

        var invalid = CreateClient(new RecordingHandler(_ => Json(
            HttpStatusCode.UnprocessableEntity,
            """{"message":"Map at least one CSV column to an import field.","errors":["Map at least one CSV column to an import field."]}""")));
        var rejected = await invalid.ValidateAsync(Guid.Parse(BatchId));
        Assert.False(rejected.Succeeded);
        Assert.Equal(["Map at least one CSV column to an import field."], rejected.Errors);
    }

    [Fact]
    public async Task CommitAsync_sends_skip_invalid_and_idempotency_key_and_parses_409_row_errors()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Accepted, DetailJson));
        var client = CreateClient(handler);

        var result = await client.CommitAsync(Guid.Parse(BatchId), skipInvalid: true, idempotencyKey: "key-123");

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(202, result.StatusCode);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://localhost/accounting/imports/" + BatchId + "/commit", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("key-123", handler.LastRequest.Headers.GetValues("Idempotency-Key").Single());
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.True(body.RootElement.GetProperty("skipInvalid").GetBoolean());

        var conflict = CreateClient(new RecordingHandler(_ => Json(
            HttpStatusCode.Conflict,
            """
            {
              "message": "Import batch has 1 invalid row(s). Fix them or commit with skipInvalid=true.",
              "invalidCount": 1,
              "errors": [
                { "rowNumber": 2, "errors": ["Email must be a valid email address."] }
              ]
            }
            """)));
        var rejected = await conflict.CommitAsync(Guid.Parse(BatchId), skipInvalid: false);
        Assert.False(rejected.Succeeded);
        Assert.Equal(409, rejected.StatusCode);
        Assert.Contains("invalid row", rejected.ErrorMessage!);
        var rowError = Assert.Single(rejected.RowErrors);
        Assert.Equal(2, rowError.RowNumber);
        Assert.Equal(["Email must be a valid email address."], rowError.Errors);
    }

    [Fact]
    public async Task CancelAsync_posts_cancel_and_returns_the_updated_detail()
    {
        var handler = new RecordingHandler(_ => Json(
            HttpStatusCode.OK,
            DetailJson.Replace("\"validated\"", "\"cancelled\"")));
        var result = await CreateClient(handler).CancelAsync(Guid.Parse(BatchId));

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal("cancelled", result.Detail!.Status);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://localhost/accounting/imports/" + BatchId + "/cancel", handler.LastRequest.RequestUri!.ToString());

        var failing = CreateClient(new RecordingHandler(_ => Json(
            HttpStatusCode.Conflict,
            """{"message":"Import batch in status 'completed' cannot be cancelled."}""")));
        var rejected = await failing.CancelAsync(Guid.Parse(BatchId));
        Assert.False(rejected.Succeeded);
        Assert.Equal(409, rejected.StatusCode);
        Assert.Contains("cannot be cancelled", rejected.ErrorMessage!);
    }

    [Fact]
    public async Task DownloadErrorsAsync_returns_file_name_and_csv_content_or_null_on_failure()
    {
        const string csv = "Name,Email,error\r\nBad,nope,Email must be a valid email address.\r\n";
        var handler = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(csv, Encoding.UTF8, "text/csv"),
            };
            response.Content.Headers.ContentDisposition =
                new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
                {
                    FileNameStar = "import-errors.csv",
                };
            return response;
        });

        var file = await CreateClient(handler).DownloadErrorsAsync(Guid.Parse(BatchId));

        Assert.NotNull(file);
        Assert.Equal("import-errors.csv", file!.FileName);
        Assert.Equal(csv, file.Content);
        Assert.Equal("http://localhost/accounting/imports/" + BatchId + "/errors.csv", handler.LastRequest!.RequestUri!.ToString());

        var missing = CreateClient(new RecordingHandler(_ => Json(HttpStatusCode.NotFound, """{"message":"Not found."}""")));
        Assert.Null(await missing.DownloadErrorsAsync(Guid.Parse(BatchId)));
    }

    private static ImportClient CreateClient(RecordingHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        return new ImportClient(httpClient, NullLogger<ImportClient>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}

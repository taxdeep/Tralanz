using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Citus.Accounting.Api.Authorization;
using Citus.Accounting.Api.Tests.Infrastructure;
using Citus.Ui.Shared.Business;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Accounts;
using Citus.Platform.Core.Imports;
using Citus.Platform.Core.Jobs;
using Citus.Platform.Core.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Modules.CompanyAccess.Memberships;
using Modules.CompanyAccess.Permissions;
using SharedKernel.Company;
using SharedKernel.Identity;

using JobStatuses = Citus.Platform.Core.Jobs.JobStatuses;

namespace Citus.Accounting.Api.Tests;

/// <summary>
/// P2.5 HTTP contract for <c>/accounting/imports</c>: session and permission
/// gates, multipart upload validation, mapping validation, sync/async
/// validation, error CSV export, commit conflicts + skipInvalid + idempotent
/// responses, cancellation and cross-company isolation.
/// </summary>
public sealed class ImportContractTests
{
    private const string ValidCsv =
        "Name,Email\n" +
        "Acme,billing@acme.test\n" +
        "Beta,\n" +
        "Bad Row,bad-email\n";

    private const string ValidMappingJson =
        """{"Name":"name","Email":"email"}""";

    [Fact]
    public async Task Unauthenticated_requests_are_rejected()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateAnonymousClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/accounting/imports")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/accounting/imports/kinds")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/accounting/imports/{Guid.NewGuid():D}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.PostAsync("/accounting/imports", CsvForm("customers", ValidCsv))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync($"/accounting/imports/{Guid.NewGuid():D}/map", new Dictionary<string, string>())).StatusCode);
    }

    [Fact]
    public async Task Kinds_endpoint_returns_the_field_catalog()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();

        var response = await client.GetAsync("/accounting/imports/kinds");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var kind = Assert.Single(doc.RootElement.EnumerateArray().ToArray());
        Assert.Equal("customers", kind.GetProperty("kind").GetString());
        Assert.Equal("Customers", kind.GetProperty("displayName").GetString());
        Assert.Equal("Customer", kind.GetProperty("entityLabel").GetString());
        Assert.Equal(new[] { "name" }, kind.GetProperty("businessKeyFields").EnumerateArray().Select(v => v.GetString()).ToArray());

        var fields = kind.GetProperty("fields").EnumerateArray().ToArray();
        Assert.Equal(2, fields.Length);
        Assert.Equal("name", fields[0].GetProperty("key").GetString());
        Assert.True(fields[0].GetProperty("required").GetBoolean());
        Assert.Equal("email", fields[1].GetProperty("key").GetString());
        Assert.Equal("email", fields[1].GetProperty("format").GetString());
        Assert.Equal(254, fields[1].GetProperty("maxLength").GetInt32());
    }

    [Fact]
    public async Task Upload_creates_an_uploaded_batch_and_rejects_malformed_requests_without_persisting()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();

        var created = await client.PostAsync("/accounting/imports", CsvForm("customers", ValidCsv));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var location = created.Headers.Location!.ToString();
        Assert.StartsWith("/accounting/imports/", location);

        using var detail = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var root = detail.RootElement;
        var id = root.GetProperty("id").GetGuid();
        Assert.Equal("customers", root.GetProperty("kind").GetString());
        Assert.Equal("customers.csv", root.GetProperty("fileName").GetString());
        Assert.Equal("uploaded", root.GetProperty("status").GetString());
        Assert.Equal(3, root.GetProperty("rowCount").GetInt32());
        Assert.Equal(new[] { "Name", "Email" }, root.GetProperty("columns").EnumerateArray().Select(v => v.GetString()).ToArray());
        Assert.Equal(3, root.GetProperty("rows").GetArrayLength());
        Assert.Equal(1, root.GetProperty("rows")[0].GetProperty("rowNumber").GetInt32());
        Assert.Equal("Acme", root.GetProperty("rows")[0].GetProperty("raw").GetProperty("Name").GetString());
        Assert.Equal("pending", root.GetProperty("rows")[0].GetProperty("status").GetString());

        var listed = await client.GetFromJsonAsync<JsonElement[]>("/accounting/imports");
        var listedRow = Assert.Single(listed!);
        Assert.Equal(id, listedRow.GetProperty("id").GetGuid());

        // Missing multipart body / wrong content type.
        var jsonBody = await client.PostAsJsonAsync("/accounting/imports", new { kind = "customers" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, jsonBody.StatusCode);

        // Unknown kind.
        var unknownKind = await client.PostAsync("/accounting/imports", CsvForm("nope", ValidCsv));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownKind.StatusCode);
        Assert.Contains("Unknown import kind", await unknownKind.Content.ReadAsStringAsync());

        // Malformed CSV (unterminated quote).
        var malformed = await client.PostAsync("/accounting/imports", CsvForm("customers", "Name\n\"oops"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, malformed.StatusCode);

        // Invalid UTF-8 bytes.
        var badBytes = new ByteArrayContent([0xFF, 0xFE, 0x00, 0x01]);
        badBytes.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        var badEncodingForm = new MultipartFormDataContent
        {
            { badBytes, "file", "bad.csv" },
            { new StringContent("customers"), "kind" },
        };
        var badEncoding = await client.PostAsync("/accounting/imports", badEncodingForm);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badEncoding.StatusCode);
        Assert.Contains("UTF-8", await badEncoding.Content.ReadAsStringAsync());

        Assert.Equal(1, harness.Store.BatchCount);
    }

    [Fact]
    public async Task Mapping_validation_reports_errors_and_saving_keeps_the_batch_uploaded()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var id = await UploadAsync(client);

        var unknownColumn = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/map",
            new Dictionary<string, string> { ["Missing"] = "name", ["Email"] = "email" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownColumn.StatusCode);
        using (var errorDoc = JsonDocument.Parse(await unknownColumn.Content.ReadAsStringAsync()))
        {
            Assert.Contains(
                errorDoc.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!),
                message => message.Contains("Missing", StringComparison.Ordinal));
        }

        var missingRequired = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/map",
            new Dictionary<string, string> { ["Email"] = "email" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingRequired.StatusCode);
        Assert.Contains("Required field 'Name' is not mapped.", await missingRequired.Content.ReadAsStringAsync());

        var saved = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/map",
            new Dictionary<string, string> { ["Name"] = "name", ["Email"] = "email", ["Notes"] = "" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var savedDoc = JsonDocument.Parse(await saved.Content.ReadAsStringAsync());
        Assert.Equal("uploaded", savedDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("name", savedDoc.RootElement.GetProperty("mapping").GetProperty("Name").GetString());
        Assert.False(savedDoc.RootElement.GetProperty("mapping").TryGetProperty("Notes", out _));

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync(
                $"/accounting/imports/{Guid.NewGuid():D}/map",
                new Dictionary<string, string> { ["Name"] = "name" })).StatusCode);
    }

    [Fact]
    public async Task Sync_validation_returns_preview_and_error_csv_exports_invalid_rows()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var id = await UploadAsync(client);
        await MapAsync(client, id);

        var validated = await client.PostAsync($"/accounting/imports/{id:D}/validate", null);
        Assert.Equal(HttpStatusCode.OK, validated.StatusCode);
        using var doc = JsonDocument.Parse(await validated.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("validated", root.GetProperty("status").GetString());
        Assert.Equal(3, root.GetProperty("rowCount").GetInt32());
        Assert.Equal(2, root.GetProperty("validCount").GetInt32());
        Assert.Equal(1, root.GetProperty("invalidCount").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, root.GetProperty("validatedAt").ValueKind);

        var rows = root.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(new[] { "valid", "valid", "invalid" }, rows.Select(r => r.GetProperty("status").GetString()).ToArray());
        Assert.Equal("billing@acme.test", rows[0].GetProperty("normalized").GetProperty("email").GetString());
        Assert.Contains(
            rows[2].GetProperty("errors").EnumerateArray().Select(e => e.GetString()!),
            message => message.Contains("Email", StringComparison.Ordinal));

        var errors = root.GetProperty("errors").EnumerateArray().ToArray();
        var errorRow = Assert.Single(errors);
        Assert.Equal(3, errorRow.GetProperty("rowNumber").GetInt32());

        var csv = await client.GetAsync($"/accounting/imports/{id:D}/errors.csv");
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        var body = await csv.Content.ReadAsStringAsync();
        Assert.StartsWith("Name,Email,error\r\n", body);
        Assert.Contains("Bad Row,bad-email,", body);
        Assert.DoesNotContain("Acme,", body);
        Assert.Equal(2, body.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);

        var list = await client.GetAsync("/accounting/imports?page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal("1", list.Headers.GetValues("X-Total-Count").Single());
    }

    [Fact]
    public async Task Sync_validation_rejects_unknown_mapping_and_invalid_states()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var id = await UploadAsync(client);

        var unmapped = await client.PostAsync($"/accounting/imports/{id:D}/validate", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unmapped.StatusCode);
        Assert.Contains("map", await unmapped.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        var missing = await client.PostAsync($"/accounting/imports/{Guid.NewGuid():D}/validate", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        harness.Store.ForceStatus(id, ImportBatchStatuses.Completed);
        var badState = await client.PostAsync($"/accounting/imports/{id:D}/validate", null);
        Assert.Equal(HttpStatusCode.Conflict, badState.StatusCode);
    }

    [Fact]
    public async Task Large_batches_enqueue_import_validate_job_and_reuse_an_active_one()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var rows = new StringBuilder("Name,Email\n");
        for (var i = 0; i < ImportLimits.SyncValidateMaxRows + 1; i++)
        {
            rows.Append($"Customer {i},c{i}@example.test\n");
        }

        var uploaded = await client.PostAsync("/accounting/imports", CsvForm("customers", rows.ToString()));
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        using var uploadDoc = JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync());
        var id = uploadDoc.RootElement.GetProperty("id").GetGuid();
        await MapAsync(client, id);

        var first = await client.PostAsync($"/accounting/imports/{id:D}/validate", null);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var jobId = firstDoc.RootElement.GetProperty("jobId").GetGuid();
        Assert.NotEqual(Guid.Empty, jobId);

        var job = Assert.Single(harness.Jobs.Jobs);
        Assert.Equal("import.validate", job.JobType);
        Assert.Equal(id, job.Payload.GetProperty("batchId").GetGuid());
        Assert.Equal(ImportTestHarness.CompanyKey, job.CompanyId);
        Assert.Equal("Validate customers - customers.csv", job.DisplayName);

        var second = await client.PostAsync($"/accounting/imports/{id:D}/validate", null);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        using var secondDoc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(jobId, secondDoc.RootElement.GetProperty("jobId").GetGuid());
        Assert.Single(harness.Jobs.Jobs);
    }

    [Fact]
    public async Task Commit_with_invalid_rows_requires_skip_invalid_and_returns_error_summary()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var id = await UploadAsync(client);
        await MapAsync(client, id);
        await ValidateAsync(client, id);

        var blocked = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/commit",
            new { skipInvalid = false });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        using var doc = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync());
        Assert.Equal(1, doc.RootElement.GetProperty("invalidCount").GetInt32());
        Assert.Contains("invalid row", doc.RootElement.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
        var errorRow = Assert.Single(doc.RootElement.GetProperty("errors").EnumerateArray().ToArray());
        Assert.Equal(3, errorRow.GetProperty("rowNumber").GetInt32());
        Assert.Empty(harness.Jobs.Jobs);

        var committed = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/commit",
            new { skipInvalid = true });
        Assert.Equal(HttpStatusCode.Accepted, committed.StatusCode);
        using var committedDoc = JsonDocument.Parse(await committed.Content.ReadAsStringAsync());
        var root = committedDoc.RootElement;
        Assert.Equal("committing", root.GetProperty("status").GetString());
        Assert.Equal(1, root.GetProperty("skippedCount").GetInt32());
        Assert.Equal(0, root.GetProperty("invalidCount").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, root.GetProperty("jobId").ValueKind);

        var job = Assert.Single(harness.Jobs.Jobs);
        Assert.Equal("import.commit", job.JobType);
        Assert.Equal(id, job.Payload.GetProperty("batchId").GetGuid());
        Assert.StartsWith($"import.commit:{id:D}:1", job.IdempotencyKey);
        Assert.Equal("Import customers - customers.csv", job.DisplayName);

        // Repeated commit returns the current committing state without a new job.
        var repeated = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/commit",
            new { skipInvalid = true });
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        using var repeatedDoc = JsonDocument.Parse(await repeated.Content.ReadAsStringAsync());
        Assert.Equal("committing", repeatedDoc.RootElement.GetProperty("status").GetString());
        Assert.Single(harness.Jobs.Jobs);
    }

    [Fact]
    public async Task Commit_guards_status_idempotency_header_and_completed_batches()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var id = await UploadAsync(client);

        var beforeValidation = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/commit",
            new { skipInvalid = false });
        Assert.Equal(HttpStatusCode.Conflict, beforeValidation.StatusCode);
        Assert.Contains("Validate the import batch", await beforeValidation.Content.ReadAsStringAsync());

        await MapAsync(client, id);
        await ValidateAsync(client, id);
        await client.PostAsJsonAsync($"/accounting/imports/{id:D}/commit", new { skipInvalid = true });

        // Header length guard fires before any state transition.
        using var longHeader = new HttpRequestMessage(HttpMethod.Post, $"/accounting/imports/{id:D}/commit")
        {
            Content = JsonContent.Create(new { skipInvalid = true }),
        };
        longHeader.Headers.TryAddWithoutValidation("Idempotency-Key", new string('k', ImportLimits.MaxIdempotencyKeyLength + 1));
        var tooLong = await client.SendAsync(longHeader);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);

        harness.Store.ForceStatus(id, ImportBatchStatuses.Completed);
        var completed = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/commit",
            new { skipInvalid = true });
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        using var completedDoc = JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
        Assert.Equal("completed", completedDoc.RootElement.GetProperty("status").GetString());

        harness.Store.ForceStatus(id, ImportBatchStatuses.Cancelled);
        var cancelled = await client.PostAsJsonAsync(
            $"/accounting/imports/{id:D}/commit",
            new { skipInvalid = true });
        Assert.Equal(HttpStatusCode.Conflict, cancelled.StatusCode);

        var missing = await client.PostAsJsonAsync(
            $"/accounting/imports/{Guid.NewGuid():D}/commit",
            new { skipInvalid = true });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Cancel_is_direct_before_commit_and_requests_job_cancel_while_committing()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var uploadedId = await UploadAsync(client);

        var direct = await client.PostAsync($"/accounting/imports/{uploadedId:D}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        using (var doc = JsonDocument.Parse(await direct.Content.ReadAsStringAsync()))
        {
            Assert.Equal("cancelled", doc.RootElement.GetProperty("status").GetString());
        }

        var again = await client.PostAsync($"/accounting/imports/{uploadedId:D}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);

        var committingId = await UploadAsync(client);
        await MapAsync(client, committingId);
        await ValidateAsync(client, committingId);
        await client.PostAsJsonAsync($"/accounting/imports/{committingId:D}/commit", new { skipInvalid = true });

        var cancelCommitting = await client.PostAsync($"/accounting/imports/{committingId:D}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelCommitting.StatusCode);
        using var commitDoc = JsonDocument.Parse(await cancelCommitting.Content.ReadAsStringAsync());
        Assert.Equal("cancelled", commitDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, harness.Jobs.CancelRequests);

        harness.Store.ForceStatus(committingId, ImportBatchStatuses.Completed);
        var completed = await client.PostAsync($"/accounting/imports/{committingId:D}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, completed.StatusCode);

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.PostAsync($"/accounting/imports/{Guid.NewGuid():D}/cancel", null)).StatusCode);
    }

    [Fact]
    public async Task Batches_of_another_company_are_not_visible()
    {
        using var harness = new ImportTestHarness();
        using var client = harness.CreateClient();
        var otherCompanyBatch = await harness.Store.CreateBatchAsync(
            "C000002",
            "U000001",
            "customers",
            "other.csv",
            ["Name", "Email"],
            [new CsvDataRow(1, ["Secret Co", "s@other.test"])],
            CancellationToken.None);

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/accounting/imports/{otherCompanyBatch.Id:D}")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync(
                $"/accounting/imports/{otherCompanyBatch.Id:D}/map",
                new Dictionary<string, string> { ["Name"] = "name", ["Email"] = "email" })).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.PostAsync($"/accounting/imports/{otherCompanyBatch.Id:D}/validate", null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync(
                $"/accounting/imports/{otherCompanyBatch.Id:D}/commit",
                new { skipInvalid = true })).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/accounting/imports/{otherCompanyBatch.Id:D}/errors.csv")).StatusCode);

        var list = await client.GetAsync("/accounting/imports");
        Assert.Equal("0", list.Headers.GetValues("X-Total-Count").Single());
    }

    [Fact]
    public async Task Missing_manage_permission_is_403_while_view_still_works()
    {
        using var harness = new ImportTestHarness();
        var owner = harness.CreateClient();
        var id = await UploadAsync(owner);
        await MapAsync(owner, id);
        await ValidateAsync(owner, id);

        harness.Permissions.ManageAllowed = false;
        using var viewer = harness.CreateClient("U000002");

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/accounting/imports")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/accounting/imports/kinds")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/accounting/imports/{id:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/accounting/imports/{id:D}/errors.csv")).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/accounting/imports", CsvForm("customers", ValidCsv))).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync(
                $"/accounting/imports/{id:D}/map",
                new Dictionary<string, string> { ["Name"] = "name", ["Email"] = "email" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/accounting/imports/{id:D}/validate", null)).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync($"/accounting/imports/{id:D}/commit", new { skipInvalid = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/accounting/imports/{id:D}/cancel", null)).StatusCode);
    }

    private static MultipartFormDataContent CsvForm(string kind, string csv, string fileName = "customers.csv")
    {
        var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        return new MultipartFormDataContent
        {
            { fileContent, "file", fileName },
            { new StringContent(kind), "kind" },
        };
    }

    private static async Task<Guid> UploadAsync(HttpClient client)
    {
        var response = await client.PostAsync("/accounting/imports", CsvForm("customers", ValidCsv));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task MapAsync(HttpClient client, Guid id)
    {
        var response = await client.PostAsync(
            $"/accounting/imports/{id:D}/map",
            new StringContent(ValidMappingJson, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task ValidateAsync(HttpClient client, Guid id)
    {
        var response = await client.PostAsync($"/accounting/imports/{id:D}/validate", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private sealed class ImportTestHarness : IDisposable
    {
        public const string CompanyKey = "C000001";

        private readonly WebApplicationFactory<global::Program> _factory;

        public ImportTestHarness()
        {
            _factory = new AccountingApiApplicationFactory()
                .WithWebHostBuilder(builder =>
                {
                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<IImportStore>();
                        services.AddSingleton<IImportStore>(Store);
                        services.RemoveAll<IImportKind>();
                        services.AddSingleton<IImportKind>(Kind);
                        services.RemoveAll<IJobStore>();
                        services.AddSingleton<IJobStore>(Jobs);
                        services.RemoveAll<IPlatformBusinessSessionRepository>();
                        services.AddSingleton<IPlatformBusinessSessionRepository>(new Sessions());
                        services.RemoveAll<IPermissionEvaluator>();
                        services.AddSingleton<IPermissionEvaluator>(Permissions);
                        services.RemoveAll<BusinessSessionDirectory>();
                        services.AddSingleton(new BusinessSessionDirectory(Options.Create(new BusinessSessionOptions
                        {
                            Companies = [new() { Id = CompanyId.FromOrdinal(1), CompanyName = "Imports Co", CompanyCode = "IMPORTS", BaseCurrencyCode = "USD" }],
                            Users =
                            [
                                new() { Id = UserId.FromOrdinal(1), Roles = ["owner"], CompanyIds = [CompanyId.FromOrdinal(1)] },
                                new() { Id = UserId.FromOrdinal(2), Roles = ["viewer"], CompanyIds = [CompanyId.FromOrdinal(1)] },
                            ],
                        })));
                    });
                });
        }

        public FakeImportStore Store { get; } = new();

        public FakeImportKind Kind { get; } = new();

        public FakeJobStore Jobs { get; } = new();

        public FakePermissionEvaluator Permissions { get; } = new();

        public HttpClient CreateAnonymousClient() => _factory.CreateClient();

        public HttpClient CreateClient(string userId = "U000001")
        {
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Add(
                BusinessAuthHeaderNames.SessionToken,
                userId == "U000002" ? "viewer-session" : "valid-session");
            client.DefaultRequestHeaders.Add(BusinessSessionHeaderNames.UserId, userId);
            client.DefaultRequestHeaders.Add(BusinessSessionHeaderNames.ActiveCompanyId, CompanyKey);
            return client;
        }

        public void Dispose() => _factory.Dispose();
    }

    private sealed class Sessions : IPlatformBusinessSessionRepository
    {
        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<PlatformBusinessSessionResult> ValidateSessionAsync(string sessionToken, CancellationToken cancellationToken) =>
            Task.FromResult(new PlatformBusinessSessionResult
            {
                Succeeded = sessionToken is "valid-session" or "viewer-session",
                UserId = UserId.FromOrdinal(sessionToken == "viewer-session" ? 2 : 1),
                ActiveCompanyId = CompanyId.FromOrdinal(1),
            });

        public Task<PlatformBusinessSessionResult> AuthenticateAsync(string login, string password, TimeSpan sessionLifetime, string? remoteIp, string? userAgent, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlatformBusinessSessionResult> SwitchActiveCompanyAsync(string sessionToken, CompanyId activeCompanyId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlatformBusinessSessionResult> CompleteSecondFactorAsync(Guid challengeId, string verificationCode, TimeSpan sessionLifetime, string? remoteIp, string? userAgent, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RevokeSessionAsync(string sessionToken, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakePermissionEvaluator : IPermissionEvaluator
    {
        public bool ManageAllowed { get; set; } = true;

        public Task<bool> IsActiveMemberAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> IsOwnerAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) => Task.FromResult(userId == UserId.FromOrdinal(1));
        public Task<bool> CanPerformOwnerOnlyActionAsync(CompanyId companyId, UserId actorId, string ownerOnlyAction, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> CanAsync(CompanyId companyId, UserId actorId, string permissionToken, CancellationToken cancellationToken) =>
            Task.FromResult(actorId == UserId.FromOrdinal(1) || ManageAllowed || !permissionToken.EndsWith(".manage", StringComparison.Ordinal));
        public Task<GrantAuthorityResult> CanGrantAsync(CompanyId companyId, UserId actorId, UserId targetId, string permissionToken, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeImportKind : IImportKind
    {
        public string Kind => "customers";

        public string DisplayName => "Customers";

        public string EntityLabel => "Customer";

        public IReadOnlyList<ImportField> Fields { get; } =
        [
            new("name", "Name", Required: true, MaxLength: 50),
            new("email", "Email", Required: false, MaxLength: 254, Format: ImportFieldFormats.Email),
        ];

        public IReadOnlyList<string> BusinessKeyFields { get; } = ["name"];

        public Task<IReadOnlyCollection<string>> ListExistingBusinessKeysAsync(
            string companyId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyCollection<string>>(new[] { "existing co" });

        public Task<ImportRowValidation> ValidateAsync(
            ImportRowContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ImportFieldRules.ValidateAndNormalize(Fields, context.Values));

        public Task<ImportRowOutcome> CommitAsync(
            ImportRowContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ImportRowOutcome.Ok(Guid.NewGuid().ToString("D")));
    }

    private sealed class FakeJobStore : IJobStore
    {
        private readonly List<PlatformJobRecord> _jobs = new();

        public IReadOnlyList<PlatformJobRecord> Jobs => _jobs.ToArray();

        public int CancelRequests { get; private set; }

        public Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken cancellationToken)
        {
            var existing = request.IdempotencyKey is null
                ? null
                : _jobs.FirstOrDefault(job => job.IdempotencyKey == request.IdempotencyKey);
            if (existing is not null)
            {
                return Task.FromResult(new JobEnqueueResult(existing, false));
            }

            var now = DateTimeOffset.UtcNow;
            var job = new PlatformJobRecord(
                Guid.NewGuid(),
                request.CompanyId,
                request.JobType,
                request.DisplayName,
                JobStatuses.Queued,
                0,
                request.Payload,
                null,
                null,
                0,
                request.MaxAttempts,
                request.IdempotencyKey,
                request.Priority,
                now,
                false,
                null,
                request.CreatedByUserId,
                now,
                null,
                null);
            _jobs.Add(job);
            return Task.FromResult(new JobEnqueueResult(job, true));
        }

        public Task<PlatformJobRecord?> GetAsync(string companyId, Guid jobId, CancellationToken cancellationToken) =>
            Task.FromResult(_jobs.FirstOrDefault(job => job.CompanyId == companyId && job.Id == jobId));

        public Task<JobPage> ListAsync(string companyId, JobListFilter filter, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<PlatformJobEventRecord>?> ListEventsAsync(
            string companyId,
            Guid jobId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PlatformJobEventRecord>?>(Array.Empty<PlatformJobEventRecord>());

        public Task<JobCancelOutcome> RequestCancelAsync(
            string companyId,
            Guid jobId,
            string? actorUserId,
            CancellationToken cancellationToken)
        {
            CancelRequests++;
            var job = _jobs.FirstOrDefault(candidate => candidate.CompanyId == companyId && candidate.Id == jobId);
            if (job is null)
            {
                return Task.FromResult(new JobCancelOutcome(JobCancelStatus.NotFound, null, "Job was not found."));
            }

            if (job.Status == JobStatuses.Queued)
            {
                var cancelled = job with
                {
                    Status = JobStatuses.Cancelled,
                    CancelRequested = true,
                    CompletedAt = DateTimeOffset.UtcNow,
                };
                Replace(cancelled);
                return Task.FromResult(new JobCancelOutcome(JobCancelStatus.Cancelled, cancelled, null, true));
            }

            if (job.Status == JobStatuses.Running)
            {
                var requested = job with { CancelRequested = true };
                Replace(requested);
                return Task.FromResult(new JobCancelOutcome(JobCancelStatus.CancelRequested, requested, null));
            }

            return Task.FromResult(new JobCancelOutcome(JobCancelStatus.NotCancellable, job, "Job is not cancellable."));
        }

        public Task<JobRetryOutcome> RequestRetryAsync(
            string companyId,
            Guid jobId,
            string? actorUserId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private void Replace(PlatformJobRecord job)
        {
            var index = _jobs.FindIndex(candidate => candidate.Id == job.Id);
            _jobs[index] = job;
        }
    }

    private sealed class FakeImportStore : IImportStore
    {
        private readonly List<BatchState> _batches = new();

        public int BatchCount => _batches.Count;

        public Task<ImportBatchRecord> CreateBatchAsync(
            string companyId,
            string? actorUserId,
            string kind,
            string fileName,
            IReadOnlyList<string> columns,
            IReadOnlyList<CsvDataRow> rows,
            CancellationToken cancellationToken)
        {
            var record = new ImportBatchRecord(
                Guid.NewGuid(),
                companyId,
                kind,
                ImportBatchStatuses.Uploaded,
                fileName,
                rows.Count,
                0,
                0,
                0,
                0,
                JsonSerializer.SerializeToElement(new Dictionary<string, string>()),
                JsonSerializer.SerializeToElement(new { columns }),
                null,
                actorUserId,
                DateTimeOffset.UtcNow,
                null,
                null);
            var states = rows
                .Select(row => new RowState
                {
                    RowNumber = row.RowNumber,
                    Raw = columns
                        .Select((column, index) => (column, value: index < row.Cells.Count ? row.Cells[index] : string.Empty))
                        .ToDictionary(item => item.column, item => item.value, StringComparer.Ordinal),
                })
                .ToList();
            _batches.Add(new BatchState { Record = record, Rows = states });
            return Task.FromResult(record);
        }

        public Task<ImportBatchRecord?> GetBatchAsync(string companyId, Guid batchId, CancellationToken cancellationToken) =>
            Task.FromResult(Find(companyId, batchId)?.Record);

        public Task<ImportBatchPage> ListBatchesAsync(string companyId, int offset, int limit, CancellationToken cancellationToken)
        {
            var items = _batches
                .Where(batch => batch.Record.CompanyId == companyId)
                .Select(batch => batch.Record)
                .OrderByDescending(record => record.CreatedAt)
                .ThenByDescending(record => record.Id)
                .ToArray();
            return Task.FromResult(new ImportBatchPage(
                items.Skip(Math.Max(0, offset)).Take(Math.Max(0, limit)).ToArray(),
                items.Length));
        }

        public Task<IReadOnlyList<ImportRowRecord>> ListRowsAsync(string companyId, Guid batchId, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            return Task.FromResult<IReadOnlyList<ImportRowRecord>>(
                batch is null ? Array.Empty<ImportRowRecord>() : batch.Rows.OrderBy(row => row.RowNumber).Select(Map).ToArray());
        }

        public Task<IReadOnlyList<ImportRowRecord>> ListPreviewRowsAsync(string companyId, Guid batchId, int limit, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            return Task.FromResult<IReadOnlyList<ImportRowRecord>>(
                batch is null
                    ? Array.Empty<ImportRowRecord>()
                    : batch.Rows.OrderBy(row => row.RowNumber).Take(limit).Select(Map).ToArray());
        }

        public Task<IReadOnlyList<Citus.Platform.Core.Imports.ImportBatchErrorRow>> ListErrorRowsAsync(string companyId, Guid batchId, int limit, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            return Task.FromResult<IReadOnlyList<Citus.Platform.Core.Imports.ImportBatchErrorRow>>(
                batch is null
                    ? Array.Empty<Citus.Platform.Core.Imports.ImportBatchErrorRow>()
                    : batch.Rows
                        .Where(row => row.Errors.Count > 0 && row.Status is ImportRowStatuses.Invalid or ImportRowStatuses.Skipped)
                        .OrderBy(row => row.RowNumber)
                        .Take(limit)
                        .Select(row => new Citus.Platform.Core.Imports.ImportBatchErrorRow(row.RowNumber, row.Errors.ToArray()))
                        .ToArray());
        }

        public Task<ImportBatchRecord?> SaveMappingAsync(
            string companyId,
            Guid batchId,
            string? actorUserId,
            IReadOnlyDictionary<string, string> mapping,
            CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null || !ImportBatchStatuses.CanMap(batch.Record.Status))
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            batch.Record = batch.Record with
            {
                Status = ImportBatchStatuses.Uploaded,
                Mapping = JsonSerializer.SerializeToElement(mapping),
                ValidCount = 0,
                InvalidCount = 0,
                ImportedCount = 0,
                SkippedCount = 0,
                ValidatedAt = null,
                CompletedAt = null,
                Summary = ColumnsSummary(batch.Record.Summary),
            };
            foreach (var row in batch.Rows)
            {
                row.Status = ImportRowStatuses.Pending;
                row.Errors = new List<string>();
                row.Normalized = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> ApplyValidationAsync(
            string companyId,
            Guid batchId,
            string? actorUserId,
            IReadOnlyDictionary<string, string> mapping,
            IReadOnlyList<ImportRowValidationEntry> entries,
            CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null || !ImportBatchStatuses.CanValidate(batch.Record.Status))
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            var byRow = entries.ToDictionary(entry => entry.RowNumber);
            var valid = 0;
            var invalid = 0;
            foreach (var row in batch.Rows)
            {
                if (!byRow.TryGetValue(row.RowNumber, out var entry))
                {
                    continue;
                }

                row.Normalized = entry.Normalized.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                row.Status = entry.Status;
                row.Errors = entry.Errors.ToList();
                if (entry.Status == ImportRowStatuses.Valid)
                {
                    valid++;
                }
                else
                {
                    invalid++;
                }
            }

            batch.Record = batch.Record with
            {
                Status = ImportBatchStatuses.Validated,
                Mapping = JsonSerializer.SerializeToElement(mapping),
                ValidCount = valid,
                InvalidCount = invalid,
                ImportedCount = 0,
                SkippedCount = 0,
                ValidatedAt = DateTimeOffset.UtcNow,
                CompletedAt = null,
            };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> TransitionToCommittingAsync(
            string companyId,
            Guid batchId,
            string? actorUserId,
            bool skipInvalid,
            CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null || batch.Record.Status is not (ImportBatchStatuses.Validated or ImportBatchStatuses.Failed))
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            if (skipInvalid)
            {
                foreach (var row in batch.Rows.Where(row => row.Status == ImportRowStatuses.Invalid))
                {
                    row.Status = ImportRowStatuses.Skipped;
                }
            }

            batch.Record = batch.Record with
            {
                Status = ImportBatchStatuses.Committing,
                CompletedAt = null,
                ValidCount = batch.Rows.Count(row => row.Status == ImportRowStatuses.Valid),
                InvalidCount = batch.Rows.Count(row => row.Status == ImportRowStatuses.Invalid),
                SkippedCount = batch.Rows.Count(row => row.Status == ImportRowStatuses.Skipped),
                Summary = MergeSummary(batch.Record.Summary, ("commitAttempt", ReadInt(batch.Record.Summary, "commitAttempt") + 1)),
            };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> SetJobIdAsync(string companyId, Guid batchId, Guid jobId, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null || batch.Record.Status is not (
                ImportBatchStatuses.Uploaded or ImportBatchStatuses.Validated or ImportBatchStatuses.Committing or ImportBatchStatuses.Failed))
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            batch.Record = batch.Record with { JobId = jobId };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> ResumeFailedAsync(string companyId, Guid batchId, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null || batch.Record.Status != ImportBatchStatuses.Failed)
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            batch.Record = batch.Record with { Status = ImportBatchStatuses.Committing };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportRowRecord?> GetNextValidRowAsync(string companyId, Guid batchId, int afterRowNumber, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            var row = batch?.Rows
                .Where(candidate => candidate.Status == ImportRowStatuses.Valid && candidate.RowNumber > afterRowNumber)
                .OrderBy(candidate => candidate.RowNumber)
                .FirstOrDefault();
            return Task.FromResult(row is null ? null : Map(row));
        }

        public Task<ImportBatchRecord?> MarkRowImportedAsync(string companyId, Guid batchId, int rowNumber, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            var row = batch?.Rows.FirstOrDefault(candidate =>
                candidate.RowNumber == rowNumber && candidate.Status == ImportRowStatuses.Valid);
            if (batch is null || row is null)
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            row.Status = ImportRowStatuses.Imported;
            row.Errors = new List<string>();
            batch.Record = batch.Record with { ImportedCount = batch.Record.ImportedCount + 1 };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> MarkRowFailedAsync(string companyId, Guid batchId, int rowNumber, string error, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            var row = batch?.Rows.FirstOrDefault(candidate =>
                candidate.RowNumber == rowNumber && candidate.Status == ImportRowStatuses.Valid);
            if (batch is null || row is null)
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            row.Status = ImportRowStatuses.Invalid;
            row.Errors = new List<string> { error };
            batch.Record = batch.Record with { InvalidCount = batch.Record.InvalidCount + 1 };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> MarkCompletedAsync(string companyId, Guid batchId, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null || batch.Record.Status != ImportBatchStatuses.Committing)
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            batch.Record = batch.Record with
            {
                Status = ImportBatchStatuses.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
                Summary = MergeSummary(
                    batch.Record.Summary,
                    ("imported", batch.Record.ImportedCount),
                    ("skipped", batch.Record.SkippedCount),
                    ("failed", batch.Record.InvalidCount),
                    ("completed", true)),
            };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> MarkFailedAsync(string companyId, Guid batchId, string error, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null)
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            batch.Record = batch.Record with
            {
                Status = ImportBatchStatuses.Failed,
                Summary = MergeSummary(batch.Record.Summary, ("error", error), ("failed", batch.Record.InvalidCount)),
            };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<ImportBatchRecord?> MarkCancelledAsync(string companyId, Guid batchId, string? actorUserId, CancellationToken cancellationToken)
        {
            var batch = Find(companyId, batchId);
            if (batch is null || batch.Record.Status is not (
                ImportBatchStatuses.Uploaded or ImportBatchStatuses.Validated or ImportBatchStatuses.Committing))
            {
                return Task.FromResult<ImportBatchRecord?>(null);
            }

            batch.Record = batch.Record with
            {
                Status = ImportBatchStatuses.Cancelled,
                CompletedAt = DateTimeOffset.UtcNow,
                Summary = MergeSummary(
                    batch.Record.Summary,
                    ("imported", batch.Record.ImportedCount),
                    ("skipped", batch.Record.SkippedCount),
                    ("failed", batch.Record.InvalidCount),
                    ("cancelled", true)),
            };
            return Task.FromResult<ImportBatchRecord?>(batch.Record);
        }

        public Task<IImportBatchLock> AcquireBatchLockAsync(Guid batchId, CancellationToken cancellationToken) =>
            Task.FromResult<IImportBatchLock>(new DummyLock());

        public void ForceStatus(Guid batchId, string status)
        {
            var batch = _batches.First(candidate => candidate.Record.Id == batchId);
            batch.Record = batch.Record with { Status = status };
        }

        private BatchState? Find(string companyId, Guid batchId) =>
            _batches.FirstOrDefault(batch => batch.Record.CompanyId == companyId && batch.Record.Id == batchId);

        private static ImportRowRecord Map(RowState row) =>
            new(
                row.RowNumber,
                new Dictionary<string, string>(row.Raw, StringComparer.Ordinal),
                new Dictionary<string, string>(row.Normalized, StringComparer.Ordinal),
                row.Status,
                row.Errors.ToArray());

        private static JsonElement ColumnsSummary(JsonElement summary)
        {
            var node = SummaryObject(summary);
            return JsonSerializer.SerializeToElement(node);
        }

        private static JsonElement MergeSummary(JsonElement summary, params (string Key, object? Value)[] pairs)
        {
            var node = SummaryObject(summary);
            foreach (var (key, value) in pairs)
            {
                node[key] = value switch
                {
                    null => null,
                    bool flag => JsonValue.Create(flag),
                    int number => JsonValue.Create(number),
                    string text => JsonValue.Create(text),
                    _ => JsonValue.Create(value.ToString()),
                };
            }

            return JsonSerializer.SerializeToElement(node);
        }

        private static JsonObject SummaryObject(JsonElement summary) =>
            summary.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(summary.GetRawText()) as JsonObject ?? new JsonObject()
                : new JsonObject();

        private static int ReadInt(JsonElement summary, string property) =>
            summary.ValueKind == JsonValueKind.Object &&
            summary.TryGetProperty(property, out var value) &&
            value.TryGetInt32(out var parsed)
                ? parsed
                : 0;

        private sealed class BatchState
        {
            public required ImportBatchRecord Record { get; set; }

            public required List<RowState> Rows { get; init; }
        }

        private sealed class RowState
        {
            public required int RowNumber { get; init; }

            public required Dictionary<string, string> Raw { get; init; }

            public Dictionary<string, string> Normalized { get; set; } = new(StringComparer.Ordinal);

            public string Status { get; set; } = ImportRowStatuses.Pending;

            public List<string> Errors { get; set; } = new();
        }

        private sealed class DummyLock : IImportBatchLock
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

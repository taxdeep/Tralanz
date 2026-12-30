using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Citus.Accounting.Api.Tests.Infrastructure;
using Citus.Platform.Core.ApiKeys;
using Citus.Platform.Core.Jobs;
using Citus.Platform.Core.Runtime;

namespace Citus.Accounting.Api.Tests;

/// <summary>
/// P2.3 contract tests for the versioned <c>/api/v1</c> surface: API key
/// authentication (uniform 401), scope enforcement (403), company scoping
/// (404 across tenants), write gates (503 maintenance / 409 non-active
/// company), shared customer-creation rules with API-key audit attribution,
/// custom-field read permission filtering, job listing/detail/cancel and the
/// generated OpenAPI document. All collaborators are in-memory fakes; nothing
/// touches PostgreSQL.
/// </summary>
public sealed class ApiV1ContractTests
{
    private const string Secret = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG";

    private static string Token(string prefix) => $"trz_{prefix}_{Secret}";

    [Fact]
    public async Task Missing_malformed_unknown_revoked_and_expired_keys_all_get_the_same_401_problem()
    {
        using var harness = new ApiV1TestHarness();
        harness.AddCompanyAKey(Token("valid001"));
        harness.AddCompanyAKey(Token("revoked1"), revoked: true);
        harness.AddCompanyAKey(Token("expired1"), expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));

        var responses = new List<HttpResponseMessage>();
        using (var anonymous = harness.CreateAnonymousClient())
        {
            responses.Add(await anonymous.GetAsync("/api/v1/me"));
        }

        using (var malformed = harness.CreateBearerClient("not-a-token"))
        {
            responses.Add(await malformed.GetAsync("/api/v1/me"));
        }

        using (var wrong = harness.CreateBearerClient(Token("unknown1")))
        {
            responses.Add(await wrong.GetAsync("/api/v1/me"));
        }

        using (var revoked = harness.CreateBearerClient(Token("revoked1")))
        {
            responses.Add(await revoked.GetAsync("/api/v1/me"));
        }

        using (var expired = harness.CreateBearerClient(Token("expired1")))
        {
            responses.Add(await expired.GetAsync("/api/v1/me"));
        }

        string? detail = null;
        foreach (var response in responses)
        {
            using var problem = await ReadProblemAsync(
                response,
                HttpStatusCode.Unauthorized,
                "https://tralanz.app/problems/unauthorized");
            var current = problem.RootElement.GetProperty("detail").GetString();
            detail ??= current;
            Assert.Equal(detail, current);
        }

        Assert.Equal("A valid API key is required.", detail);
        Assert.Empty(harness.ApiKeys.Touched);
    }

    [Fact]
    public async Task Valid_key_authenticates_via_bearer_or_x_api_key_header_and_returns_me()
    {
        using var harness = new ApiV1TestHarness();
        var token = Token("keyme001");
        var key = harness.AddCompanyAKey(token, scopes: new[] { ApiKeyScopes.CustomersRead });

        using var bearer = harness.CreateBearerClient(token);
        var first = await bearer.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using (var document = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            var root = document.RootElement;
            Assert.Equal(key.Id, root.GetProperty("keyId").GetGuid());
            Assert.Equal(key.KeyPrefix, root.GetProperty("keyPrefix").GetString());
            Assert.Equal(key.Name, root.GetProperty("keyName").GetString());
            var company = root.GetProperty("company");
            Assert.Equal(ApiV1TestHarness.CompanyAId, company.GetProperty("id").GetString());
            Assert.Equal("Alpha Trading", company.GetProperty("name").GetString());
            Assert.Equal("ALP001", company.GetProperty("code").GetString());
            Assert.Equal("active", company.GetProperty("status").GetString());
            Assert.Equal(
                new[] { "customers:read" },
                root.GetProperty("scopes").EnumerateArray().Select(item => item.GetString()).ToArray());
        }

        using var header = harness.CreateHeaderClient(token);
        var second = await header.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        // The 60-second last_used_at throttle allows only the first request to write.
        Assert.Single(harness.ApiKeys.Touched);
        Assert.Equal(key.Id, harness.ApiKeys.Touched[0].KeyId);
    }

    [Fact]
    public async Task Missing_scope_is_403_and_write_scope_does_not_imply_read()
    {
        using var harness = new ApiV1TestHarness();
        harness.AddCompanyAKey(Token("read0001"), scopes: new[] { ApiKeyScopes.CustomersRead });

        using (var client = harness.CreateBearerClient(Token("read0001")))
        {
            var jobs = await client.GetAsync("/api/v1/jobs");
            using var problem = await ReadProblemAsync(
                jobs,
                HttpStatusCode.Forbidden,
                "https://tralanz.app/problems/forbidden");
            Assert.Contains("jobs:read", problem.RootElement.GetProperty("detail").GetString());
        }

        var writeToken = Token("write001");
        harness.AddCompanyAKey(writeToken, scopes: new[] { ApiKeyScopes.CustomersWrite });
        using var writer = harness.CreateBearerClient(writeToken);

        var list = await writer.GetAsync("/api/v1/customers");
        using (var problem = await ReadProblemAsync(
                   list,
                   HttpStatusCode.Forbidden,
                   "https://tralanz.app/problems/forbidden"))
        {
            Assert.Contains("customers:read", problem.RootElement.GetProperty("detail").GetString());
        }

        var created = await writer.PostAsJsonAsync(
            "/api/v1/customers",
            new { displayName = "Write Only Co", defaultCurrencyCode = "USD" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    [Fact]
    public async Task Customers_list_and_get_are_scoped_to_key_company()
    {
        using var harness = new ApiV1TestHarness();
        harness.AddCompanyAKey(Token("custread"), scopes: new[] { ApiKeyScopes.CustomersRead });
        var first = harness.Customers.Seed(ApiV1TestHarness.CompanyAId, "Alpha One");
        var second = harness.Customers.Seed(ApiV1TestHarness.CompanyAId, "Alpha Two");
        var other = harness.Customers.Seed(ApiV1TestHarness.CompanyBId, "Beta One");

        using var client = harness.CreateBearerClient(Token("custread"));

        var pageResponse = await client.GetAsync("/api/v1/customers?page=1&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        Assert.Equal("2", pageResponse.Headers.GetValues("X-Total-Count").Single());
        using (var page = JsonDocument.Parse(await pageResponse.Content.ReadAsStringAsync()))
        {
            var root = page.RootElement;
            Assert.Equal(1, root.GetProperty("page").GetInt32());
            Assert.Equal(1, root.GetProperty("pageSize").GetInt32());
            Assert.Equal(2, root.GetProperty("total").GetInt32());
            var items = root.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal(first.Id, items[0].GetProperty("id").GetGuid());
            Assert.Equal("Alpha One", items[0].GetProperty("displayName").GetString());
            Assert.True(items[0].GetProperty("isActive").GetBoolean());
        }

        var detail = await client.GetAsync($"/api/v1/customers/{second.Id:D}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var document = JsonDocument.Parse(await detail.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Alpha Two", document.RootElement.GetProperty("displayName").GetString());
            Assert.Equal(second.EntityNumber, document.RootElement.GetProperty("entityNumber").GetString());
        }

        var crossTenant = await client.GetAsync($"/api/v1/customers/{other.Id:D}");
        using (var problem = await ReadProblemAsync(
                   crossTenant,
                   HttpStatusCode.NotFound,
                   "https://tralanz.app/problems/not-found"))
        {
            Assert.Contains("API key's company", problem.RootElement.GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task Customer_create_uses_shared_rules_and_audits_api_key_attribution()
    {
        using var harness = new ApiV1TestHarness();
        var token = Token("custwrit");
        var key = harness.AddCompanyAKey(token, scopes: new[] { ApiKeyScopes.CustomersWrite });
        using var client = harness.CreateBearerClient(token);

        var response = await client.PostAsJsonAsync(
            "/api/v1/customers",
            new { displayName = "Created Via API", defaultCurrencyCode = "eur", email = "ap@example.test" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Guid createdId;
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var root = document.RootElement;
            createdId = root.GetProperty("id").GetGuid();
            Assert.Equal("Created Via API", root.GetProperty("displayName").GetString());
            Assert.Equal("EUR", root.GetProperty("defaultCurrencyCode").GetString());
            Assert.Equal("ap@example.test", root.GetProperty("email").GetString());
        }

        Assert.Equal($"/api/v1/customers/{createdId:D}", response.Headers.Location?.OriginalString);
        Assert.Contains((ApiV1TestHarness.CompanyAId, "eur"), harness.Currency.Enabled);
        Assert.Contains(ApiV1TestHarness.CompanyAId, harness.Projection.Invalidated);
        Assert.Contains(harness.Customers.Rows, row => row.Id == createdId && row.CompanyId.Value == ApiV1TestHarness.CompanyAId);

        var audit = Assert.Single(harness.Audit.Written);
        Assert.Equal(ApiV1TestHarness.CompanyAId, audit.CompanyId.Value);
        Assert.Equal(key.Id.ToString("D"), audit.Actor.ApiKeyId);
        Assert.Null(audit.Actor.UserId);
        Assert.Equal(key.KeyPrefix, audit.Actor.KeyPrefix);
        Assert.Equal(createdId, audit.Customer.Id);

        var missingName = await client.PostAsJsonAsync(
            "/api/v1/customers",
            new { displayName = "", defaultCurrencyCode = "USD" });
        using (var problem = await ReadProblemAsync(
                   missingName,
                   HttpStatusCode.UnprocessableEntity,
                   "https://tralanz.app/problems/validation-failed"))
        {
            Assert.Equal("Display name is required.", problem.RootElement.GetProperty("detail").GetString());
        }

        var missingCurrency = await client.PostAsJsonAsync(
            "/api/v1/customers",
            new { displayName = "No Currency", defaultCurrencyCode = "" });
        using (var problem = await ReadProblemAsync(
                   missingCurrency,
                   HttpStatusCode.UnprocessableEntity,
                   "https://tralanz.app/problems/validation-failed"))
        {
            Assert.Equal("Default currency code is required.", problem.RootElement.GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task Write_gates_block_maintenance_503_and_non_active_company_409_while_reads_pass()
    {
        using var harness = new ApiV1TestHarness();
        var token = Token("gate0001");
        harness.AddCompanyAKey(token, scopes: new[] { ApiKeyScopes.CustomersRead, ApiKeyScopes.CustomersWrite });
        using var client = harness.CreateBearerClient(token);

        harness.RuntimeState.MaintenanceState = new PlatformMaintenanceState
        {
            Enabled = true,
            Message = "Down for upgrade",
        };

        var blocked = await client.PostAsJsonAsync(
            "/api/v1/customers",
            new { displayName = "Blocked Co", defaultCurrencyCode = "USD" });
        using (var problem = await ReadProblemAsync(
                   blocked,
                   HttpStatusCode.ServiceUnavailable,
                   "https://tralanz.app/problems/service-unavailable"))
        {
            Assert.Equal("Down for upgrade", problem.RootElement.GetProperty("detail").GetString());
        }

        var readDuringMaintenance = await client.GetAsync("/api/v1/customers");
        Assert.Equal(HttpStatusCode.OK, readDuringMaintenance.StatusCode);

        harness.RuntimeState.MaintenanceState = null;
        var suspendedToken = Token("suspend1");
        harness.ApiKeys.AddKey(
            suspendedToken,
            ApiV1TestHarness.CompanyCId,
            "Gamma Trading",
            "GAM001",
            "suspended",
            new[] { ApiKeyScopes.CustomersRead, ApiKeyScopes.CustomersWrite });
        using var suspended = harness.CreateBearerClient(suspendedToken);

        Assert.Equal(HttpStatusCode.OK, (await suspended.GetAsync("/api/v1/customers")).StatusCode);
        var conflict = await suspended.PostAsJsonAsync(
            "/api/v1/customers",
            new { displayName = "Suspended Co", defaultCurrencyCode = "USD" });
        using (var problem = await ReadProblemAsync(
                   conflict,
                   HttpStatusCode.Conflict,
                   "https://tralanz.app/problems/conflict"))
        {
            Assert.Contains("suspended", problem.RootElement.GetProperty("detail").GetString());
        }
    }

    [Fact]
    public async Task Jobs_list_detail_and_cancel_are_company_scoped()
    {
        using var harness = new ApiV1TestHarness();
        harness.AddCompanyAKey(Token("jobsread"), scopes: new[] { ApiKeyScopes.JobsRead });
        harness.AddCompanyAKey(Token("jobswrit"), scopes: new[] { ApiKeyScopes.JobsWrite });

        var queuedA = harness.Jobs.SeedJob(ApiV1TestHarness.CompanyAId, JobStatuses.Queued);
        harness.Jobs.SeedEvent(queuedA, "Job queued");
        var doneA = harness.Jobs.SeedJob(ApiV1TestHarness.CompanyAId, JobStatuses.Succeeded, "webhook.test");
        var queuedB = harness.Jobs.SeedJob(ApiV1TestHarness.CompanyBId, JobStatuses.Queued);

        using var reader = harness.CreateBearerClient(Token("jobsread"));

        var list = await reader.GetAsync("/api/v1/jobs?status=queued&page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal("1", list.Headers.GetValues("X-Total-Count").Single());
        using (var page = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            var root = page.RootElement;
            Assert.Equal(1, root.GetProperty("total").GetInt32());
            var items = root.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal(queuedA.Id, items[0].GetProperty("id").GetGuid());
            Assert.Equal(JobStatuses.Queued, items[0].GetProperty("status").GetString());
        }

        var invalidStatus = await reader.GetAsync("/api/v1/jobs?status=bogus");
        using (var problem = await ReadProblemAsync(
                   invalidStatus,
                   HttpStatusCode.UnprocessableEntity,
                   "https://tralanz.app/problems/validation-failed"))
        {
            Assert.Contains("bogus", problem.RootElement.GetProperty("detail").GetString());
        }

        var detail = await reader.GetAsync($"/api/v1/jobs/{queuedA.Id:D}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var document = JsonDocument.Parse(await detail.Content.ReadAsStringAsync()))
        {
            var root = document.RootElement;
            Assert.Equal(queuedA.Id, root.GetProperty("job").GetProperty("id").GetGuid());
            Assert.Equal("Import customers", root.GetProperty("job").GetProperty("displayName").GetString());
            var events = root.GetProperty("events");
            Assert.Equal(1, events.GetArrayLength());
            Assert.Equal("Job queued", events[0].GetProperty("message").GetString());
        }

        var crossTenant = await reader.GetAsync($"/api/v1/jobs/{queuedB.Id:D}");
        using (var problem = await ReadProblemAsync(
                   crossTenant,
                   HttpStatusCode.NotFound,
                   "https://tralanz.app/problems/not-found"))
        {
            Assert.Contains("API key's company", problem.RootElement.GetProperty("detail").GetString());
        }

        var readOnlyCancel = await reader.PostAsync($"/api/v1/jobs/{queuedA.Id:D}/cancel", content: null);
        using (var problem = await ReadProblemAsync(
                   readOnlyCancel,
                   HttpStatusCode.Forbidden,
                   "https://tralanz.app/problems/forbidden"))
        {
            Assert.Contains("jobs:write", problem.RootElement.GetProperty("detail").GetString());
        }

        using var writer = harness.CreateBearerClient(Token("jobswrit"));
        var cancelled = await writer.PostAsync($"/api/v1/jobs/{queuedA.Id:D}/cancel", content: null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        using (var document = JsonDocument.Parse(await cancelled.Content.ReadAsStringAsync()))
        {
            Assert.Equal(JobStatuses.Cancelled, document.RootElement.GetProperty("status").GetString());
        }

        var notCancellable = await writer.PostAsync($"/api/v1/jobs/{doneA.Id:D}/cancel", content: null);
        using (var problem = await ReadProblemAsync(
                   notCancellable,
                   HttpStatusCode.Conflict,
                   "https://tralanz.app/problems/conflict"))
        {
            Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("detail").GetString()));
        }

        var missing = await writer.PostAsync($"/api/v1/jobs/{Guid.NewGuid():D}/cancel", content: null);
        using var missingProblem = await ReadProblemAsync(
            missing,
            HttpStatusCode.NotFound,
            "https://tralanz.app/problems/not-found");
        Assert.False(string.IsNullOrWhiteSpace(missingProblem.RootElement.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task Customer_custom_fields_only_return_fields_without_read_permission()
    {
        using var harness = new ApiV1TestHarness();
        harness.AddCompanyAKey(Token("cfread01"), scopes: new[] { ApiKeyScopes.CustomFieldsRead });
        var customer = harness.Customers.Seed(ApiV1TestHarness.CompanyAId, "Alpha One");
        harness.CustomFields.AddDefinition(ApiV1TestHarness.CompanyAId, "secret_note", "Secret", readPermission: "customers.view", displayOrder: 0);
        harness.CustomFields.AddDefinition(ApiV1TestHarness.CompanyAId, "tier", "Tier", displayOrder: 1);
        harness.CustomFields.AddDefinition(ApiV1TestHarness.CompanyAId, "inactive_key", "Inactive", isActive: false, displayOrder: 2);
        harness.CustomFields.SetValue("customers", customer.Id, "tier", JsonSerializer.SerializeToElement("gold"));
        harness.CustomFields.SetValue("customers", customer.Id, "secret_note", JsonSerializer.SerializeToElement("hidden"));

        using var client = harness.CreateBearerClient(Token("cfread01"));
        var response = await client.GetAsync($"/api/v1/customers/{customer.Id:D}/custom-fields");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var root = document.RootElement;
            Assert.Equal("customers", root.GetProperty("entityName").GetString());
            Assert.Equal(customer.Id, root.GetProperty("entityId").GetGuid());
            var fields = root.GetProperty("fields");
            Assert.Equal(1, fields.GetArrayLength());
            Assert.Equal("tier", fields[0].GetProperty("fieldKey").GetString());
            Assert.Equal("Tier", fields[0].GetProperty("label").GetString());
            Assert.Equal("text", fields[0].GetProperty("fieldType").GetString());
            Assert.Equal("gold", fields[0].GetProperty("value").GetString());
            Assert.DoesNotContain("secret_note", root.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("inactive_key", root.GetRawText(), StringComparison.Ordinal);
        }

        var unknown = await client.GetAsync($"/api/v1/customers/{Guid.NewGuid():D}/custom-fields");
        using var problem = await ReadProblemAsync(
            unknown,
            HttpStatusCode.NotFound,
            "https://tralanz.app/problems/not-found");
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task Openapi_document_is_anonymous_and_describes_the_api_v1_surface()
    {
        using var harness = new ApiV1TestHarness();
        using var client = harness.CreateAnonymousClient();

        var response = await client.GetAsync("/api/v1/openapi.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.StartsWith("3.1", root.GetProperty("openapi").GetString(), StringComparison.Ordinal);
        Assert.Equal("Tralanz Platform API", root.GetProperty("info").GetProperty("title").GetString());

        var paths = root.GetProperty("paths");
        var pathNames = paths.EnumerateObject()
            .Select(path => path.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            new[]
            {
                "/api/v1/customers",
                "/api/v1/customers/{customerId}",
                "/api/v1/customers/{customerId}/custom-fields",
                "/api/v1/jobs",
                "/api/v1/jobs/{jobId}",
                "/api/v1/jobs/{jobId}/cancel",
                "/api/v1/me",
            },
            pathNames);

        var schemes = root.GetProperty("components").GetProperty("securitySchemes");
        Assert.Equal("http", schemes.GetProperty("BearerAuth").GetProperty("type").GetString());
        Assert.Equal("bearer", schemes.GetProperty("BearerAuth").GetProperty("scheme").GetString());
        Assert.Equal("apiKey", schemes.GetProperty("ApiKeyHeader").GetProperty("type").GetString());
        Assert.Equal("header", schemes.GetProperty("ApiKeyHeader").GetProperty("in").GetString());
        Assert.Equal("X-Api-Key", schemes.GetProperty("ApiKeyHeader").GetProperty("name").GetString());

        var listCustomers = paths.GetProperty("/api/v1/customers").GetProperty("get");
        AssertScopes(listCustomers, "customers:read");
        AssertHasBothSecuritySchemes(listCustomers);
        AssertHasParameters(listCustomers, "page", "pageSize", "q");
        AssertHasHeader(listCustomers, "200", "X-Total-Count");

        var createCustomer = paths.GetProperty("/api/v1/customers").GetProperty("post");
        AssertScopes(createCustomer, "customers:write");
        AssertHasBothSecuritySchemes(createCustomer);

        var me = paths.GetProperty("/api/v1/me").GetProperty("get");
        Assert.Empty(me.GetProperty("x-required-scopes").EnumerateArray());
        AssertHasBothSecuritySchemes(me);

        var listJobs = paths.GetProperty("/api/v1/jobs").GetProperty("get");
        AssertScopes(listJobs, "jobs:read");
        AssertHasParameters(listJobs, "status", "page", "pageSize");
        AssertHasHeader(listJobs, "200", "X-Total-Count");

        var cancelJob = paths.GetProperty("/api/v1/jobs/{jobId}/cancel").GetProperty("post");
        AssertScopes(cancelJob, "jobs:write");

        var customFields = paths.GetProperty("/api/v1/customers/{customerId}/custom-fields").GetProperty("get");
        AssertScopes(customFields, "custom_fields:read");
    }

    private static async Task<JsonDocument> ReadProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode expected,
        string expectedType)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        try
        {
            var root = document.RootElement;
            Assert.Equal(expectedType, root.GetProperty("type").GetString());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("title").GetString()));
            Assert.Equal((int)expected, root.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("detail").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("traceId").GetString()));
        }
        catch
        {
            document.Dispose();
            throw;
        }

        return document;
    }

    private static void AssertScopes(JsonElement operation, string expectedScope)
    {
        var scopes = operation.GetProperty("x-required-scopes")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        Assert.Equal(new[] { expectedScope }, scopes);
    }

    private static void AssertHasBothSecuritySchemes(JsonElement operation)
    {
        var names = operation.GetProperty("security")
            .EnumerateArray()
            .SelectMany(requirement => requirement.EnumerateObject().Select(entry => entry.Name))
            .ToArray();
        Assert.Contains("BearerAuth", names);
        Assert.Contains("ApiKeyHeader", names);
    }

    private static void AssertHasParameters(JsonElement operation, params string[] expectedNames)
    {
        var names = operation.GetProperty("parameters")
            .EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString())
            .ToArray();
        foreach (var name in expectedNames)
        {
            Assert.Contains(name, names);
        }
    }

    private static void AssertHasHeader(JsonElement operation, string statusCode, string headerName)
    {
        var headers = operation.GetProperty("responses").GetProperty(statusCode).GetProperty("headers");
        Assert.True(headers.TryGetProperty(headerName, out _), $"Expected response header '{headerName}' on {statusCode}.");
    }
}

using System.Globalization;
using System.Text.Json;
using Citus.Accounting.Api.Authorization;
using Citus.Accounting.Application.Abstractions;
using Citus.Accounting.Application.CustomFields;
using Citus.Platform.Core.ApiKeys;
using Citus.Platform.Core.Jobs;
using Microsoft.AspNetCore.RateLimiting;
using SharedKernel.Persistence;
using UiJobs = Citus.Ui.Shared.Business;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>Marker metadata for paged list endpoints (documents X-Total-Count).</summary>
internal sealed record ApiV1PagedEndpointMetadata
{
    public static ApiV1PagedEndpointMetadata Instance { get; } = new();
}

internal sealed record ApiV1CompanyResponse(string Id, string Code, string Name, string Status);

internal sealed record ApiV1MeResponse(
    Guid KeyId,
    string KeyName,
    string KeyPrefix,
    ApiV1CompanyResponse Company,
    IReadOnlyList<string> Scopes);

internal sealed record ApiV1PageResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

internal sealed record ApiV1CustomerResponse(
    Guid Id,
    string EntityNumber,
    string? CustomerNumber,
    string DisplayName,
    string DefaultCurrencyCode,
    string? Email,
    string? Phone,
    string? AddressLine,
    string? City,
    string? ProvinceState,
    string? PostalCode,
    string? Country,
    string? TaxId,
    string? Notes,
    Guid? PaymentTermId,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal sealed record ApiV1JobDetailResponse(
    UiJobs.JobSummary Job,
    IReadOnlyList<UiJobs.JobEventSummary> Events);

internal sealed record ApiV1CustomFieldValueResponse(
    string FieldKey,
    string Label,
    string FieldType,
    JsonElement? Value);

internal sealed record ApiV1CustomFieldsResponse(
    string EntityName,
    Guid EntityId,
    IReadOnlyList<ApiV1CustomFieldValueResponse> Fields);

/// <summary>
/// P2.3 versioned public API at <c>/api/v1</c>. Every route is guarded by
/// <see cref="ApiKeyAuthenticationFilter"/> (API key only, no business
/// session) plus a per-key rate limiter. Company identity always comes from
/// the authenticated key principal and is never read from the request body /
/// query string. Errors use RFC 7807 ProblemDetails. Existing
/// <c>/accounting/*</c> endpoints are untouched.
/// </summary>
internal static class ApiV1Endpoints
{
    public static void MapApiV1Endpoints(this WebApplication app)
    {
        var v1 = app.MapGroup("/api/v1");
        v1.AddApiKeyAuthentication();
        v1.RequireRateLimiting("api-key");

        // ------------------------------------------------------------------
        // Identity
        // ------------------------------------------------------------------

        v1.MapGet(
            "/me",
            (ApiKeyContextAccessor contextAccessor, HttpContext httpContext) =>
            {
                var principal = contextAccessor.Current;
                if (principal is null)
                {
                    return ApiV1Problems.Unauthorized(httpContext);
                }

                return Results.Ok(new ApiV1MeResponse(
                    principal.KeyId,
                    principal.KeyName,
                    principal.KeyPrefix,
                    new ApiV1CompanyResponse(
                        principal.CompanyId,
                        principal.CompanyCode,
                        principal.CompanyName,
                        principal.CompanyStatus),
                    principal.Scopes.ToArray()));
            })
            .WithName("GetCurrentApiKey")
            .WithTags("API Keys")
            .WithSummary("Describe the API key used for this request.")
            .Produces<ApiV1MeResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .WithMetadata(ApiKeyScopeMetadata.AnyValidKey);

        // ------------------------------------------------------------------
        // Customers
        // ------------------------------------------------------------------

        v1.MapGet(
            "/customers",
            async (
                ApiKeyContextAccessor contextAccessor,
                ICustomerStore store,
                HttpContext httpContext,
                CancellationToken cancellationToken,
                int? page = null,
                int? pageSize = null,
                string? q = null) =>
            {
                var principal = contextAccessor.Current!;
                var paging = ListPaging.Resolve(page, pageSize, q, null);
                var paged = await store.ListPageAsync(
                    CompanyId.Parse(principal.CompanyId),
                    includeInactive: false,
                    paging.Query,
                    paging.Sort,
                    paging.Offset,
                    paging.Limit,
                    cancellationToken);

                httpContext.Response.Headers["X-Total-Count"] = paged.Total.ToString(CultureInfo.InvariantCulture);
                var items = paged.Items.Select(ToCustomer).ToArray();
                return Results.Ok(new ApiV1PageResponse<ApiV1CustomerResponse>(
                    items,
                    paging.Page,
                    paging.PageSize,
                    paged.Total));
            })
            .WithName("ListCustomers")
            .WithTags("Customers")
            .WithSummary("List active customers in the key's company.")
            .Produces<ApiV1PageResponse<ApiV1CustomerResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .WithMetadata(new ApiKeyScopeMetadata(ApiKeyScopes.CustomersRead))
            .WithMetadata(ApiV1PagedEndpointMetadata.Instance);

        v1.MapGet(
            "/customers/{customerId:guid}",
            async (
                Guid customerId,
                ApiKeyContextAccessor contextAccessor,
                ICustomerStore store,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                var principal = contextAccessor.Current!;
                var customer = await store.GetByIdAsync(
                    CompanyId.Parse(principal.CompanyId),
                    customerId,
                    cancellationToken);
                return customer is null
                    ? ApiV1Problems.NotFound(httpContext, "Customer was not found in the API key's company.")
                    : Results.Ok(ToCustomer(customer));
            })
            .WithName("GetCustomer")
            .WithTags("Customers")
            .WithSummary("Get one customer from the key's company.")
            .Produces<ApiV1CustomerResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithMetadata(new ApiKeyScopeMetadata(ApiKeyScopes.CustomersRead));

        v1.MapPost(
            "/customers",
            async (
                CustomerUpsertHttpRequest? request,
                ApiKeyContextAccessor contextAccessor,
                CustomerCreationService customerCreation,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                var principal = contextAccessor.Current!;
                if (request is null)
                {
                    return ApiV1Problems.ValidationFailed(httpContext, "A customer payload is required.");
                }

                var companyId = CompanyId.Parse(principal.CompanyId);
                var outcome = await customerCreation.CreateAsync(
                    companyId,
                    CustomerAuditActor.FromApiKey(principal.KeyId, principal.KeyPrefix),
                    CustomerCreationService.ToUpsertRequest(request),
                    cancellationToken);

                return outcome.Status switch
                {
                    CustomerCreateStatus.Ok => Results.Created(
                        $"/api/v1/customers/{outcome.Customer!.Id:D}",
                        ToCustomer(outcome.Customer!)),
                    CustomerCreateStatus.Conflict => ApiV1Problems.Conflict(
                        httpContext,
                        outcome.Message ?? "Customer could not be created."),
                    _ => ApiV1Problems.ValidationFailed(
                        httpContext,
                        outcome.Message ?? "Customer payload is invalid."),
                };
            })
            .WithName("CreateCustomer")
            .WithTags("Customers")
            .WithSummary("Create a customer in the key's company using the shared customer master rules.")
            .Accepts<CustomerUpsertHttpRequest>("application/json")
            .Produces<ApiV1CustomerResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithMetadata(new ApiKeyScopeMetadata(ApiKeyScopes.CustomersWrite));

        v1.MapGet(
            "/customers/{customerId:guid}/custom-fields",
            async (
                Guid customerId,
                ApiKeyContextAccessor contextAccessor,
                CustomFieldWorkflow workflow,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                var principal = contextAccessor.Current!;
                var outcome = await workflow.GetValuesForApiKeyAsync(
                    CompanyId.Parse(principal.CompanyId),
                    CustomFieldEntityCatalog.Customers,
                    customerId,
                    cancellationToken);

                return outcome.Status switch
                {
                    CustomFieldOperationStatus.Ok when outcome.View is not null => Results.Ok(
                        new ApiV1CustomFieldsResponse(
                            outcome.View.EntityName,
                            outcome.View.EntityId,
                            outcome.View.Fields.Select(field => new ApiV1CustomFieldValueResponse(
                                field.Definition.FieldKey,
                                field.Definition.Label,
                                field.Definition.FieldType,
                                field.Value is { } value ? value.Clone() : null)).ToArray())),
                    CustomFieldOperationStatus.NotFound => ApiV1Problems.NotFound(
                        httpContext,
                        outcome.Message ?? "Customer was not found in the API key's company."),
                    _ => ApiV1Problems.ValidationFailed(
                        httpContext,
                        outcome.Message ?? "Custom fields could not be read."),
                };
            })
            .WithName("GetCustomerCustomFields")
            .WithTags("Custom Fields")
            .WithSummary("List custom-field values visible to an API key (fields without read_permission only).")
            .Produces<ApiV1CustomFieldsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithMetadata(new ApiKeyScopeMetadata(ApiKeyScopes.CustomFieldsRead));

        // ------------------------------------------------------------------
        // Jobs
        // ------------------------------------------------------------------

        v1.MapGet(
            "/jobs",
            async (
                ApiKeyContextAccessor contextAccessor,
                JobWorkflow workflow,
                HttpContext httpContext,
                CancellationToken cancellationToken,
                string? status = null,
                int? page = null,
                int? pageSize = null) =>
            {
                var principal = contextAccessor.Current!;
                var paging = ListPaging.Resolve(page, pageSize, null, null);
                var outcome = await workflow.ListAsync(
                    principal.CompanyId,
                    status,
                    query: null,
                    paging.Offset,
                    paging.Limit,
                    cancellationToken);
                if (outcome.Status == JobListStatus.Invalid)
                {
                    return ApiV1Problems.ValidationFailed(httpContext, outcome.Message ?? "Invalid job filter.");
                }

                var items = outcome.Page!.Items.Select(PlatformJobsEndpoints.ToSummary).ToArray();
                httpContext.Response.Headers["X-Total-Count"] = outcome.Page.Total.ToString(CultureInfo.InvariantCulture);
                return Results.Ok(new ApiV1PageResponse<UiJobs.JobSummary>(
                    items,
                    paging.Page,
                    paging.PageSize,
                    outcome.Page.Total));
            })
            .WithName("ListJobs")
            .WithTags("Jobs")
            .WithSummary("List background jobs in the key's company.")
            .Produces<ApiV1PageResponse<UiJobs.JobSummary>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithMetadata(new ApiKeyScopeMetadata(ApiKeyScopes.JobsRead))
            .WithMetadata(ApiV1PagedEndpointMetadata.Instance);

        v1.MapGet(
            "/jobs/{jobId:guid}",
            async (
                Guid jobId,
                ApiKeyContextAccessor contextAccessor,
                JobWorkflow workflow,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                var principal = contextAccessor.Current!;
                var job = await workflow.GetAsync(principal.CompanyId, jobId, cancellationToken);
                if (job is null)
                {
                    return ApiV1Problems.NotFound(httpContext, "Job was not found in the API key's company.");
                }

                var events = await workflow.ListEventsAsync(principal.CompanyId, jobId, cancellationToken)
                    ?? Array.Empty<PlatformJobEventRecord>();
                return Results.Ok(new ApiV1JobDetailResponse(
                    PlatformJobsEndpoints.ToSummary(job),
                    events.Select(PlatformJobsEndpoints.ToEventSummary).ToArray()));
            })
            .WithName("GetJob")
            .WithTags("Jobs")
            .WithSummary("Get a background job with its event summary.")
            .Produces<ApiV1JobDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithMetadata(new ApiKeyScopeMetadata(ApiKeyScopes.JobsRead));

        v1.MapPost(
            "/jobs/{jobId:guid}/cancel",
            async (
                Guid jobId,
                ApiKeyContextAccessor contextAccessor,
                JobWorkflow workflow,
                HttpContext httpContext,
                CancellationToken cancellationToken) =>
            {
                var principal = contextAccessor.Current!;
                var outcome = await workflow.CancelAsync(
                    principal.CompanyId,
                    jobId,
                    actorUserId: null,
                    cancellationToken);
                return outcome.Status switch
                {
                    JobCancelStatus.Cancelled or JobCancelStatus.CancelRequested =>
                        Results.Ok(PlatformJobsEndpoints.ToSummary(outcome.Job!)),
                    JobCancelStatus.NotFound => ApiV1Problems.NotFound(
                        httpContext,
                        outcome.Message ?? "Job was not found in the API key's company."),
                    _ => ApiV1Problems.Conflict(
                        httpContext,
                        outcome.Message ?? "Job cannot be cancelled."),
                };
            })
            .WithName("CancelJob")
            .WithTags("Jobs")
            .WithSummary("Request cancellation of a background job (idempotent for cancelled jobs).")
            .Produces<UiJobs.JobSummary>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithMetadata(new ApiKeyScopeMetadata(ApiKeyScopes.JobsWrite));
    }

    private static ApiV1CustomerResponse ToCustomer(CustomerRecord customer) => new(
        customer.Id,
        customer.EntityNumber,
        customer.CustomerNumber,
        customer.DisplayName,
        customer.DefaultCurrencyCode,
        customer.Email,
        customer.Phone,
        customer.AddressLine,
        customer.City,
        customer.ProvinceState,
        customer.PostalCode,
        customer.Country,
        customer.TaxId,
        customer.Notes,
        customer.PaymentTermId,
        customer.IsActive,
        customer.CreatedAt,
        customer.UpdatedAt);
}

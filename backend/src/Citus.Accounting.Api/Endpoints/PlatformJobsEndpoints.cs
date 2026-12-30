using System.Globalization;
using System.Text.Json;
using Citus.Accounting.Api.Authorization;
using Citus.Platform.Core.Jobs;
using Modules.CompanyAccess.Memberships;
using SharedKernel.Persistence;
using UiJobs = Citus.Ui.Shared.Business;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// P2.2 job center endpoints under <c>/accounting/jobs</c>. Company identity
/// comes from the signed business session only; the store additionally filters
/// every query by that company id. Listing/detail/events require
/// <c>settings.jobs.view</c>; create/cancel/retry require
/// <c>settings.jobs.manage</c>.
/// </summary>
internal static class PlatformJobsEndpoints
{
    public static RouteGroupBuilder MapPlatformJobsEndpoints(this RouteGroupBuilder accounting)
    {
        accounting.MapPost(
            "/jobs",
            async (
                CreateJobRequest? request,
                HttpContext httpContext,
                BusinessSessionContextAccessor sessionAccessor,
                JobWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var headerKey = httpContext.Request.Headers["Idempotency-Key"].ToString();
                var idempotencyKey = string.IsNullOrWhiteSpace(headerKey)
                    ? request?.IdempotencyKey
                    : headerKey;

                var outcome = await workflow.EnqueueAsync(
                    new JobEnqueueDraft
                    {
                        CompanyId = session.ActiveCompanyId.Value,
                        JobType = request?.JobType,
                        DisplayName = request?.DisplayName,
                        Payload = request?.Payload,
                        IdempotencyKey = idempotencyKey,
                        Priority = request?.Priority,
                        MaxAttempts = request?.MaxAttempts,
                        CreatedByUserId = session.UserId.Value,
                    },
                    cancellationToken);

                return outcome.Status switch
                {
                    JobEnqueueStatus.Created => Results.Created(
                        $"/accounting/jobs/{outcome.Job!.Id:D}",
                        ToSummary(outcome.Job!)),
                    JobEnqueueStatus.Existing => Results.Ok(ToSummary(outcome.Job!)),
                    _ => Results.Json(
                        new { message = outcome.Message ?? "Invalid job request." },
                        statusCode: StatusCodes.Status422UnprocessableEntity),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsJobsManage);

        accounting.MapGet(
            "/jobs",
            async (
                HttpContext httpContext,
                BusinessSessionContextAccessor sessionAccessor,
                JobWorkflow workflow,
                CancellationToken cancellationToken,
                string? status = null,
                string? q = null,
                int? page = null,
                int? pageSize = null) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var paging = ListPaging.Resolve(page, pageSize, q, null);
                var outcome = await workflow.ListAsync(
                    session.ActiveCompanyId.Value,
                    status,
                    paging.Query,
                    paging.Offset,
                    paging.Limit,
                    cancellationToken);
                if (outcome.Status == JobListStatus.Invalid)
                {
                    return Results.Json(
                        new { message = outcome.Message ?? "Invalid job filter." },
                        statusCode: StatusCodes.Status422UnprocessableEntity);
                }

                var rows = outcome.Page!.Items.Select(ToSummary).ToArray();
                httpContext.Response.Headers["X-Total-Count"] = outcome.Page.Total.ToString(CultureInfo.InvariantCulture);
                return Results.Ok(rows);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsJobsView);

        accounting.MapGet(
            "/jobs/{jobId:guid}",
            async (
                Guid jobId,
                BusinessSessionContextAccessor sessionAccessor,
                JobWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var job = await workflow.GetAsync(session.ActiveCompanyId.Value, jobId, cancellationToken);
                return job is null
                    ? Results.NotFound(new { message = "Job was not found in the active company." })
                    : Results.Ok(ToSummary(job));
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsJobsView);

        accounting.MapGet(
            "/jobs/{jobId:guid}/events",
            async (
                Guid jobId,
                BusinessSessionContextAccessor sessionAccessor,
                JobWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var events = await workflow.ListEventsAsync(session.ActiveCompanyId.Value, jobId, cancellationToken);
                return events is null
                    ? Results.NotFound(new { message = "Job was not found in the active company." })
                    : Results.Ok(events.Select(ToEventSummary).ToArray());
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsJobsView);

        accounting.MapPost(
            "/jobs/{jobId:guid}/cancel",
            async (
                Guid jobId,
                BusinessSessionContextAccessor sessionAccessor,
                JobWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.CancelAsync(
                    session.ActiveCompanyId.Value,
                    jobId,
                    session.UserId.Value,
                    cancellationToken);
                return outcome.Status switch
                {
                    JobCancelStatus.Cancelled or JobCancelStatus.CancelRequested => Results.Ok(ToSummary(outcome.Job!)),
                    JobCancelStatus.NotFound => Results.NotFound(new { message = outcome.Message ?? "Job was not found in the active company." }),
                    _ => Results.Json(
                        new { message = outcome.Message ?? "Job cannot be cancelled." },
                        statusCode: StatusCodes.Status409Conflict),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsJobsManage);

        accounting.MapPost(
            "/jobs/{jobId:guid}/retry",
            async (
                Guid jobId,
                BusinessSessionContextAccessor sessionAccessor,
                JobWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.RetryAsync(
                    session.ActiveCompanyId.Value,
                    jobId,
                    session.UserId.Value,
                    cancellationToken);
                return outcome.Status switch
                {
                    JobRetryStatus.Requeued => Results.Ok(ToSummary(outcome.Job!)),
                    JobRetryStatus.NotFound => Results.NotFound(new { message = outcome.Message ?? "Job was not found in the active company." }),
                    _ => Results.Json(
                        new { message = outcome.Message ?? "Job cannot be retried." },
                        statusCode: StatusCodes.Status409Conflict),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsJobsManage);

        return accounting;
    }

    private static bool TryResolveSession(
        BusinessSessionContextAccessor accessor,
        out BusinessSessionContext session,
        out IResult? unauthorized)
    {
        var current = accessor.Current;
        if (current is null || string.IsNullOrEmpty(current.ActiveCompanyId.Value))
        {
            session = null!;
            unauthorized = Results.Unauthorized();
            return false;
        }

        session = current;
        unauthorized = null;
        return true;
    }

    internal static UiJobs.JobSummary ToSummary(PlatformJobRecord job) => new()
    {
        Id = job.Id,
        JobType = job.JobType,
        DisplayName = job.DisplayName,
        Status = job.Status,
        Progress = job.Progress,
        ErrorMessage = job.ErrorMessage,
        Attempts = job.Attempts,
        MaxAttempts = job.MaxAttempts,
        IdempotencyKey = job.IdempotencyKey,
        Priority = job.Priority,
        AvailableAt = job.AvailableAt,
        CancelRequested = job.CancelRequested,
        CreatedAt = job.CreatedAt,
        StartedAt = job.StartedAt,
        CompletedAt = job.CompletedAt,
        Result = job.Result,
    };

    internal static UiJobs.JobEventSummary ToEventSummary(PlatformJobEventRecord jobEvent) => new()
    {
        Id = jobEvent.Id,
        Level = jobEvent.Level,
        Message = jobEvent.Message,
        Data = jobEvent.Data,
        CreatedAt = jobEvent.CreatedAt,
    };

    internal sealed record CreateJobRequest(
        string? JobType,
        string? DisplayName,
        JsonElement? Payload,
        string? IdempotencyKey,
        int? Priority,
        int? MaxAttempts);
}

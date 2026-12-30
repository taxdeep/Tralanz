using Citus.Accounting.Api.Authorization;
using Citus.Platform.Core.Webhooks;
using Modules.CompanyAccess.Memberships;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// P2.4 webhook management under <c>/accounting/platform/webhooks</c>.
/// Session-authenticated; view requires <c>settings.webhooks.view</c> and all
/// mutations require <c>settings.webhooks.manage</c>. Secret plaintext appears
/// only in the create response and in an explicit secret-rotation update.
/// </summary>
internal static class PlatformWebhooksEndpoints
{
    public static RouteGroupBuilder MapPlatformWebhooksEndpoints(this RouteGroupBuilder accounting)
    {
        accounting.MapGet(
            "/platform/webhooks",
            async (
                BusinessSessionContextAccessor sessionAccessor,
                IWebhookStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var subscriptions = await store.ListSubscriptionsAsync(session.ActiveCompanyId.Value, cancellationToken);
                return Results.Ok(subscriptions.Select(ToSummary).ToArray());
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsWebhooksView);

        accounting.MapPost(
            "/platform/webhooks",
            async (
                HttpContext httpContext,
                WebhookSubscriptionDraft? request,
                BusinessSessionContextAccessor sessionAccessor,
                WebhookSubscriptionWorkflow workflow,
                IWebhookStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var validation = await workflow.ValidateAsync(request, isCreate: true, cancellationToken);
                if (validation.Command is null)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, validation.Error ?? "Invalid webhook subscription.");
                }

                var outcome = await store.CreateSubscriptionAsync(
                    session.ActiveCompanyId.Value,
                    session.UserId.Value,
                    validation.Command,
                    cancellationToken);

                return outcome.Status switch
                {
                    WebhookSubscriptionWriteStatus.Ok => Results.Created(
                        $"/accounting/platform/webhooks/{outcome.Subscription!.Id:D}",
                        new WebhookSubscriptionCreatedResponse(ToSummary(outcome.Subscription!), outcome.Secret!)),
                    WebhookSubscriptionWriteStatus.DuplicateName => Problem(StatusCodes.Status409Conflict, outcome.Message!),
                    _ => Problem(StatusCodes.Status422UnprocessableEntity, outcome.Message ?? "Invalid webhook subscription."),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsWebhooksManage);

        accounting.MapPut(
            "/platform/webhooks/{id:guid}",
            async (
                HttpContext httpContext,
                Guid id,
                WebhookSubscriptionDraft? request,
                BusinessSessionContextAccessor sessionAccessor,
                WebhookSubscriptionWorkflow workflow,
                IWebhookStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var validation = await workflow.ValidateAsync(request, isCreate: false, cancellationToken);
                if (validation.Command is null)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, validation.Error ?? "Invalid webhook subscription.");
                }

                var outcome = await store.UpdateSubscriptionAsync(
                    session.ActiveCompanyId.Value,
                    id,
                    session.UserId.Value,
                    validation.Command,
                    cancellationToken);

                return outcome.Status switch
                {
                    WebhookSubscriptionWriteStatus.Ok => Results.Ok(
                        new WebhookSubscriptionUpdateResponse(ToSummary(outcome.Subscription!), outcome.Secret)),
                    WebhookSubscriptionWriteStatus.NotFound => Problem(StatusCodes.Status404NotFound, outcome.Message!),
                    WebhookSubscriptionWriteStatus.DuplicateName => Problem(StatusCodes.Status409Conflict, outcome.Message!),
                    _ => Problem(StatusCodes.Status422UnprocessableEntity, outcome.Message ?? "Invalid webhook subscription."),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsWebhooksManage);

        accounting.MapDelete(
            "/platform/webhooks/{id:guid}",
            async (
                HttpContext httpContext,
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                IWebhookStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await store.DeleteSubscriptionAsync(
                    session.ActiveCompanyId.Value,
                    id,
                    session.UserId.Value,
                    cancellationToken);

                return outcome.Status switch
                {
                    WebhookSubscriptionWriteStatus.Ok => Results.NoContent(),
                    WebhookSubscriptionWriteStatus.NotFound => Problem(StatusCodes.Status404NotFound, outcome.Message!),
                    WebhookSubscriptionWriteStatus.HasPendingDeliveries => Problem(StatusCodes.Status409Conflict, outcome.Message!),
                    _ => Problem(StatusCodes.Status422UnprocessableEntity, outcome.Message ?? "Cannot delete webhook subscription."),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsWebhooksManage);

        accounting.MapPost(
            "/platform/webhooks/{id:guid}/test",
            async (
                HttpContext httpContext,
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                IWebhookStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var deliveryId = await store.CreateTestDeliveryAsync(
                    session.ActiveCompanyId.Value,
                    id,
                    session.UserId.Value,
                    cancellationToken);

                return deliveryId is null
                    ? Problem(StatusCodes.Status404NotFound, "Active webhook subscription was not found in the active company.")
                    : Results.Accepted($"/accounting/platform/webhooks/deliveries/{deliveryId.Value:D}", new { deliveryId });
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsWebhooksManage);

        accounting.MapGet(
            "/platform/webhooks/{id:guid}/deliveries",
            async (
                HttpContext httpContext,
                Guid id,
                string? status,
                int? page,
                int? pageSize,
                BusinessSessionContextAccessor sessionAccessor,
                IWebhookStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var subscription = await store.GetSubscriptionAsync(session.ActiveCompanyId.Value, id, cancellationToken);
                if (subscription is null)
                {
                    return Problem(StatusCodes.Status404NotFound, "Webhook subscription was not found in the active company.");
                }

                if (status is not null && !WebhookDeliveryStatuses.IsValid(status))
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, "Unknown delivery status.");
                }

                var result = await store.ListDeliveriesAsync(
                    session.ActiveCompanyId.Value,
                    id,
                    status,
                    page ?? 1,
                    pageSize ?? 25,
                    cancellationToken);

                httpContext.Response.Headers["X-Total-Count"] = result.Total.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Ok(result.Items.Select(ToSummary).ToArray());
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsWebhooksView);

        accounting.MapPost(
            "/platform/webhooks/deliveries/{id:guid}/retry",
            async (
                HttpContext httpContext,
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                IWebhookStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await store.RetryDeliveryAsync(
                    session.ActiveCompanyId.Value,
                    id,
                    session.UserId.Value,
                    cancellationToken);

                return outcome.Status switch
                {
                    WebhookRetryStatus.Ok => Results.Ok(ToSummary(outcome.Delivery!)),
                    WebhookRetryStatus.NotFound => Problem(StatusCodes.Status404NotFound, outcome.Message!),
                    _ => Problem(StatusCodes.Status409Conflict, outcome.Message!),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsWebhooksManage);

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

    private static IResult Problem(int status, string message) =>
        Results.Json(new { message }, statusCode: status);

    private static WebhookSubscriptionSummary ToSummary(WebhookSubscriptionRecord record) => new(
        record.Id,
        record.Name,
        record.TargetUrl,
        record.EventTypes,
        record.IsActive,
        record.Description,
        record.HasSecret,
        record.SecretPrefix,
        record.CreatedAt,
        record.CreatedByUserId,
        record.UpdatedAt,
        record.UpdatedByUserId);

    private static WebhookDeliverySummary ToSummary(WebhookDeliveryRecord record) => new(
        record.Id,
        record.SubscriptionId,
        record.EventId,
        record.EventType,
        record.Status,
        record.Attempts,
        record.NextAttemptAt,
        record.LastStatusCode,
        record.LastError,
        record.ResponseExcerpt,
        record.CreatedAt,
        record.CompletedAt);

    internal sealed record WebhookSubscriptionSummary(
        Guid Id,
        string Name,
        string TargetUrl,
        string[] EventTypes,
        bool IsActive,
        string Description,
        bool HasSecret,
        string SecretPrefix,
        DateTimeOffset CreatedAt,
        string? CreatedByUserId,
        DateTimeOffset UpdatedAt,
        string? UpdatedByUserId);

    internal sealed record WebhookSubscriptionCreatedResponse(
        WebhookSubscriptionSummary Subscription,
        string Secret);

    internal sealed record WebhookSubscriptionUpdateResponse(
        WebhookSubscriptionSummary Subscription,
        string? Secret);

    internal sealed record WebhookDeliverySummary(
        Guid Id,
        Guid SubscriptionId,
        Guid EventId,
        string EventType,
        string Status,
        int Attempts,
        DateTimeOffset NextAttemptAt,
        int? LastStatusCode,
        string? LastError,
        string? ResponseExcerpt,
        DateTimeOffset CreatedAt,
        DateTimeOffset? CompletedAt);
}

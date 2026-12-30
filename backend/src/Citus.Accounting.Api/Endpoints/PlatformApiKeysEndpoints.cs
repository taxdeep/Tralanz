using Citus.Accounting.Api.Authorization;
using Citus.Platform.Core.ApiKeys;
using Modules.CompanyAccess.Memberships;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// P2.3 API key management under <c>/accounting/platform/api-keys</c>.
/// Session-authenticated (same business session guard as every
/// <c>/accounting/*</c> route). Viewing requires
/// <c>settings.api_keys.view</c>; creating and revoking require
/// <c>settings.api_keys.manage</c>. The plaintext token is returned only by
/// the create response and is never persisted or listed.
/// </summary>
internal static class PlatformApiKeysEndpoints
{
    public static RouteGroupBuilder MapPlatformApiKeysEndpoints(this RouteGroupBuilder accounting)
    {
        accounting.MapGet(
            "/platform/api-keys",
            async (
                BusinessSessionContextAccessor sessionAccessor,
                ApiKeyWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var keys = await workflow.ListAsync(session.ActiveCompanyId.Value, cancellationToken);
                return Results.Ok(keys.Select(ToSummary).ToArray());
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsApiKeysView);

        accounting.MapPost(
            "/platform/api-keys",
            async (
                ApiKeyCreateRequest? request,
                BusinessSessionContextAccessor sessionAccessor,
                ApiKeyWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.CreateAsync(
                    session.ActiveCompanyId.Value,
                    session.UserId.Value,
                    new ApiKeyCreateDraft(request?.Name, request?.Scopes, request?.ExpiresAt),
                    cancellationToken);

                if (outcome.Status != ApiKeyCreateStatus.Ok || outcome.Key is null)
                {
                    return Results.Json(
                        new { message = outcome.Message ?? "Invalid API key request." },
                        statusCode: StatusCodes.Status422UnprocessableEntity);
                }

                var created = ToCreated(outcome.Key, outcome.Token!);
                return Results.Created(
                    $"/accounting/platform/api-keys/{outcome.Key.Id:D}",
                    created);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsApiKeysManage);

        accounting.MapPost(
            "/platform/api-keys/{id:guid}/revoke",
            async (
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                ApiKeyWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.RevokeAsync(
                    session.ActiveCompanyId.Value,
                    id,
                    session.UserId.Value,
                    cancellationToken);
                return outcome.Status switch
                {
                    ApiKeyRevokeStatus.Revoked or ApiKeyRevokeStatus.AlreadyRevoked => Results.Ok(ToSummary(outcome.Key!)),
                    _ => Results.NotFound(new { message = "API key was not found in the active company." }),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsApiKeysManage);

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

    private static ApiKeySummaryResponse ToSummary(PlatformApiKeyRecord record) => new(
        record.Id,
        record.Name,
        record.KeyPrefix,
        record.Scopes.ToArray(),
        record.CreatedByUserId,
        record.CreatedAt,
        record.LastUsedAt,
        record.ExpiresAt,
        record.RevokedAt,
        record.RevokedByUserId);

    private static ApiKeyCreatedResponse ToCreated(PlatformApiKeyRecord record, string token) => new(
        record.Id,
        record.Name,
        record.KeyPrefix,
        record.Scopes.ToArray(),
        record.CreatedByUserId,
        record.CreatedAt,
        record.LastUsedAt,
        record.ExpiresAt,
        record.RevokedAt,
        record.RevokedByUserId,
        token);

    internal sealed record ApiKeyCreateRequest(string? Name, IReadOnlyList<string>? Scopes, DateTimeOffset? ExpiresAt);

    internal sealed record ApiKeySummaryResponse(
        Guid Id,
        string Name,
        string KeyPrefix,
        IReadOnlyList<string> Scopes,
        string? CreatedByUserId,
        DateTimeOffset CreatedAt,
        DateTimeOffset? LastUsedAt,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? RevokedAt,
        string? RevokedByUserId);

    internal sealed record ApiKeyCreatedResponse(
        Guid Id,
        string Name,
        string KeyPrefix,
        IReadOnlyList<string> Scopes,
        string? CreatedByUserId,
        DateTimeOffset CreatedAt,
        DateTimeOffset? LastUsedAt,
        DateTimeOffset? ExpiresAt,
        DateTimeOffset? RevokedAt,
        string? RevokedByUserId,
        string Token);
}

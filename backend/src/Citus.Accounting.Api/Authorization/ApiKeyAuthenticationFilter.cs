using Citus.Accounting.Api.Endpoints;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.ApiKeys;
using Microsoft.Extensions.Logging;

namespace Citus.Accounting.Api.Authorization;

/// <summary>
/// Endpoint filter for the <c>/api/v1</c> group. Authenticates
/// <c>Authorization: Bearer &lt;token&gt;</c> / <c>X-Api-Key</c> against the
/// SHA-256 key hash, enforces revocation / expiry (uniform 401), company
/// write gates (maintenance 503, read-only company 409) and the scope
/// declared by <see cref="ApiKeyScopeMetadata"/> (403). The resolved
/// <see cref="ApiKeyPrincipal"/> is published on <see cref="ApiKeyContextAccessor"/>.
/// </summary>
internal static class ApiKeyAuthenticationFilter
{
    public static RouteGroupBuilder AddApiKeyAuthentication(this RouteGroupBuilder group)
    {
        group.AddEndpointFilterFactory((_, next) => async invocationContext =>
        {
            var http = invocationContext.HttpContext;
            var metadata = http.GetEndpoint()?.Metadata.GetMetadata<ApiKeyScopeMetadata>();
            if (metadata is null)
            {
                // Fail closed: an /api/v1 endpoint without declared scope
                // metadata is a wiring defect, never implicitly public.
                return ApiV1Problems.Unauthorized(http);
            }

            var services = http.RequestServices;
            var store = services.GetRequiredService<IApiKeyStore>();
            var runtimeState = services.GetRequiredService<IPlatformRuntimeStateRepository>();
            var contextAccessor = services.GetRequiredService<ApiKeyContextAccessor>();
            var usageTracker = services.GetRequiredService<ApiKeyUsageTracker>();
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("api.v1.auth");

            var token = ApiKeyRequestReader.TryReadToken(http.Request);
            if (token is null || !ApiKeyToken.LooksLikeToken(token))
            {
                return ApiV1Problems.Unauthorized(http);
            }

            PlatformApiKeyAuthRecord? auth;
            try
            {
                auth = await store.FindByHashAsync(ApiKeyToken.Hash(token), http.RequestAborted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "API key lookup failed.");
                return ApiV1Problems.InternalError(http);
            }

            var now = DateTimeOffset.UtcNow;
            if (auth is null || !ApiKeyValidationPolicy.IsValid(auth.Key, now))
            {
                return ApiV1Problems.Unauthorized(http);
            }

            if (IsWriteMethod(http.Request.Method))
            {
                var maintenanceState = await runtimeState.GetMaintenanceStateAsync(http.RequestAborted);
                if (maintenanceState?.Enabled == true)
                {
                    return ApiV1Problems.Maintenance(http, maintenanceState.Message);
                }

                if (!string.Equals(auth.CompanyStatus, "active", StringComparison.Ordinal))
                {
                    return ApiV1Problems.Conflict(
                        http,
                        $"Company '{auth.CompanyName}' is '{auth.CompanyStatus}' and allows read-only access only.");
                }
            }

            if (!metadata.RequiresAnyValidKey &&
                !auth.Key.Scopes.Contains(metadata.RequiredScope, StringComparer.Ordinal))
            {
                return ApiV1Problems.Forbidden(
                    http,
                    $"This endpoint requires the '{metadata.RequiredScope}' scope.");
            }

            var principal = new ApiKeyPrincipal(
                auth.Key.Id,
                auth.Key.KeyPrefix,
                auth.Key.Name,
                auth.Key.CompanyId,
                auth.CompanyName,
                auth.CompanyCode,
                auth.CompanyStatus,
                auth.Key.Scopes);
            contextAccessor.Set(principal);

            if (usageTracker.ShouldTouch(principal.KeyId, now))
            {
                try
                {
                    await store.TouchLastUsedAsync(principal.KeyId, now, http.RequestAborted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // last_used_at is best-effort telemetry; never fail the request.
                    logger.LogWarning(ex, "Unable to update last_used_at for API key {KeyId}.", principal.KeyId);
                }
            }

            return await next(invocationContext);
        });

        return group;
    }

    private static bool IsWriteMethod(string method) =>
        HttpMethods.IsPost(method) ||
        HttpMethods.IsPut(method) ||
        HttpMethods.IsPatch(method) ||
        HttpMethods.IsDelete(method);
}

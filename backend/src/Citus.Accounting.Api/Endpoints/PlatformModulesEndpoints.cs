using Citus.Accounting.Api;
using Citus.Accounting.Api.Authorization;
using Citus.Platform.Core.Modules;
using Modules.Company.FeatureManagement;
using Modules.CompanyAccess.Memberships;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// Read-only platform module surface (P2.0). Lists the validated manifest
/// registry together with the active company's toggle state.
/// </summary>
public static class PlatformModulesEndpoints
{
    public static RouteGroupBuilder MapPlatformModulesEndpoints(this RouteGroupBuilder accounting)
    {
        accounting.MapGet(
            "/platform/modules",
            async (
                BusinessSessionContextAccessor sessionAccessor,
                ModuleRegistry registry,
                ICompanyModuleFlagWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                var session = sessionAccessor.Current;
                if (session is null || string.IsNullOrEmpty(session.ActiveCompanyId.Value))
                {
                    return Results.Unauthorized();
                }

                var flags = await workflow.ListAsync(session.ActiveCompanyId, cancellationToken);
                var enabledByKey = flags.ToDictionary(
                    static flag => flag.ModuleKey,
                    static flag => flag.Enabled,
                    StringComparer.Ordinal);

                var rows = registry.Modules.Select(manifest => new
                {
                    id = manifest.Id,
                    name = manifest.Name,
                    description = manifest.Description,
                    category = manifest.Category,
                    version = manifest.Version,
                    activationMode = manifest.Activation.Mode,
                    defaultEnabled = manifest.Activation.DefaultEnabled,
                    enabled = enabledByKey.TryGetValue(manifest.Id, out var enabled) && enabled,
                    dependsOn = manifest.DependsOn,
                    postingContract = manifest.PostingContract,
                    uninstallPolicy = manifest.UninstallPolicy,
                }).ToArray();

                return Results.Ok(rows);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsModulesToggle);

        return accounting;
    }
}

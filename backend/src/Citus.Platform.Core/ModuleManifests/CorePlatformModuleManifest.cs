using Citus.Platform.Core.Modules;

namespace Citus.Platform.Core.ModuleManifests;

/// <summary>Declarative manifest for the platform kernel (identity, RLS, audit, metadata).</summary>
public sealed class CorePlatformModuleManifest : IModuleManifest
{
    public ModuleManifestV1 Manifest { get; } = new()
    {
        SchemaVersion = 1,
        Id = "core.platform",
        Name = "Tralanz Platform",
        Description = "Shared kernel for identity, tenant isolation, permissions, and platform entity metadata.",
        Category = "core",
        Version = "1.0.0",
        Display = new ModuleDisplay { Title = "Platform", NavSection = "settings", Icon = "ShieldLock" },
        DependsOn = [],
        Activation = new ModuleActivation
        {
            Mode = "always_on",
            DefaultEnabled = false,
            TogglePermission = null,
        },
        Schema = new ModuleSchema { Migrations = [] },
        Permissions = ["settings.modules.toggle", "settings.permissions.view", "settings.permissions.assign"],
        Entities = ["users", "companies", "company_memberships", "business_sessions", "platform_modules", "platform_entities"],
        NavContributions = [],
        PostingContract = "none",
        ExtensionPoints = [],
        UninstallPolicy = "metadata_only",
    };
}

using Citus.Platform.Core.Modules;

namespace Citus.Platform.Core.ModuleManifests;

/// <summary>Declarative manifest for company profile, books, calendars, and currencies.</summary>
public sealed class CoreCompanyModuleManifest : IModuleManifest
{
    public ModuleManifestV1 Manifest { get; } = new()
    {
        SchemaVersion = 1,
        Id = "core.company",
        Name = "Tralanz Company",
        Description = "Company profile, books, calendars, currencies, and company-scoped settings.",
        Category = "core",
        Version = "1.0.0",
        Display = new ModuleDisplay { Title = "Company", NavSection = "Settings", Icon = "Building" },
        DependsOn = ["core.platform"],
        Activation = new ModuleActivation
        {
            Mode = "always_on",
            DefaultEnabled = false,
            TogglePermission = null,
        },
        Schema = new ModuleSchema { Migrations = [] },
        Permissions = ["settings.company.view", "settings.company.edit"],
        Entities = [],
        NavContributions = [],
        PostingContract = "none",
        ExtensionPoints = [],
        UninstallPolicy = "metadata_only",
    };
}

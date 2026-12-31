using Citus.Platform.Core.Modules;

namespace Citus.Platform.Core.ModuleManifests;

/// <summary>Declarative manifest for the persistent job center and staged imports.</summary>
public sealed class CoreJobsModuleManifest : IModuleManifest
{
    public ModuleManifestV1 Manifest { get; } = new()
    {
        SchemaVersion = 1,
        Id = "core.jobs",
        Name = "Job Center",
        Description = "Persistent background jobs, progress tracking, retries, and staged imports.",
        Category = "platform",
        Version = "1.0.0",
        Display = new ModuleDisplay { Title = "Job Center", NavSection = "settings", Icon = "Activity" },
        DependsOn = ["core.platform"],
        Activation = new ModuleActivation
        {
            Mode = "always_on",
            DefaultEnabled = false,
            TogglePermission = null,
        },
        Schema = new ModuleSchema
        {
            Migrations =
            [
                "deploy/migrations/2026-12-30-job-center.sql",
                "deploy/migrations/2026-12-30-phase2-imports.sql",
            ],
        },
        Permissions = ["settings.jobs.view", "settings.jobs.manage", "settings.imports.view", "settings.imports.manage"],
        Entities = [],
        NavContributions = [],
        PostingContract = "none",
        ExtensionPoints = ["job.handler"],
        UninstallPolicy = "block_if_data_exists",
    };
}

using Citus.Platform.Core.Modules;

namespace Citus.Platform.Core.ModuleManifests;

/// <summary>Declarative manifest for custom fields, API keys, and webhook subscriptions.</summary>
public sealed class CoreExtensionModuleManifest : IModuleManifest
{
    public ModuleManifestV1 Manifest { get; } = new()
    {
        SchemaVersion = 1,
        Id = "core.extension",
        Name = "Extensions",
        Description = "Custom fields, API keys, and webhook subscriptions for company extensions.",
        Category = "platform",
        Version = "1.0.0",
        Display = new ModuleDisplay { Title = "Extensions", NavSection = "Settings", Icon = "Puzzle" },
        DependsOn = ["core.platform"],
        Activation = new ModuleActivation
        {
            Mode = "always_on",
            DefaultEnabled = false,
            TogglePermission = null,
        },
        Schema = new ModuleSchema { Migrations = ["deploy/migrations/2026-12-30-phase2-webhooks.sql"] },
        Permissions =
        [
            "settings.custom_fields.view",
            "settings.custom_fields.manage",
            "settings.api_keys.view",
            "settings.api_keys.manage",
            "settings.webhooks.view",
            "settings.webhooks.manage",
        ],
        Entities = [],
        NavContributions = [],
        PostingContract = "none",
        ExtensionPoints = ["custom_field.value", "webhook.subscription"],
        UninstallPolicy = "block_if_data_exists",
    };
}

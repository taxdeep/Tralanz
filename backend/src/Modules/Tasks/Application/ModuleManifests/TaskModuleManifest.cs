namespace Citus.Modules.Tasks.Application.ModuleManifests;

/// <summary>
/// Declarative manifest for the opt-in Task module. The activation key, nav
/// contributions, permissions and migration must match the existing
/// company-flag wiring exactly so the manifest-driven catalog is behaviour
/// equivalent for <c>task</c>.
/// </summary>
public sealed class TaskModuleManifest : Citus.Platform.Core.Modules.IModuleManifest
{
    public Citus.Platform.Core.Modules.ModuleManifestV1 Manifest { get; } = new()
    {
        SchemaVersion = 1,
        Id = "task",
        Name = "Task",
        Description = "Service-delivery execution units. Records work done, accepts AP direct cost, and signals AR for billing.",
        Category = "business",
        Version = "1.0.0",
        Display = new Citus.Platform.Core.Modules.ModuleDisplay
        {
            Title = "Tasks",
            NavSection = "tasks",
            Icon = "Activity",
        },
        DependsOn = ["core.company", "core.platform"],
        Activation = new Citus.Platform.Core.Modules.ModuleActivation
        {
            Mode = "company_flag",
            DefaultEnabled = false,
            TogglePermission = "settings.modules.toggle",
        },
        Schema = new Citus.Platform.Core.Modules.ModuleSchema
        {
            Migrations = ["deploy/migrations/2026-05-19-task-module-and-permission-catalog.sql"],
        },
        Permissions =
        [
            "task.view",
            "task.view.all",
            "task.create",
            "task.edit",
            "task.complete",
            "task.cancel",
            "task.bill",
            "task.export",
            "task.archive.read",
            "task.report.margin",
        ],
        Entities = ["task", "task_line"],
        NavContributions =
        [
            new Citus.Platform.Core.Modules.ModuleNavContribution
            {
                Section = "tasks",
                Title = "Tasks",
                Href = "tasks",
                ModuleKey = "task",
            },
            new Citus.Platform.Core.Modules.ModuleNavContribution
            {
                Section = "tasks",
                Title = "Margin Report",
                Href = "tasks/reports/margin",
                ModuleKey = "task",
            },
        ],
        PostingContract = "Tasks -> Engines.Posting (SourceType=TaskDirectCost)",
        ExtensionPoints = [],
        UninstallPolicy = "block_if_data_exists",
    };
}

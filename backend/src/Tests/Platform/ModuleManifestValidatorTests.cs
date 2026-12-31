using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Bootstrap;
using Citus.Platform.Core.BuiltIn;
using Citus.Platform.Core.Metadata;
using Citus.Platform.Core.ModuleManifests;
using Citus.Platform.Core.Modules;
using Citus.Platform.Core.Services;
using Xunit;

namespace Tests.Platform;

public sealed class ModuleManifestValidatorTests
{
    private static readonly ModuleManifestValidationOptions DefaultOptions = new()
    {
        KnownPermissions = new HashSet<string>(StringComparer.Ordinal)
        {
            "settings.modules.toggle",
            "task.view",
        },
    };

    [Fact]
    public void Validate_orders_dependencies_before_dependents()
    {
        var result = ModuleManifestValidator.Validate(
            [
                Manifest("task", dependsOn: ["core.platform"]),
                Manifest("core.platform", category: "core", activation: AlwaysOn()),
            ],
            DefaultOptions);

        Assert.True(result.IsValid);
        Assert.Equal(["core.platform", "task"], result.OrderedModules.Select(m => m.Id).ToArray());
    }

    [Fact]
    public void Validate_reports_null_entry_as_M000()
    {
        var result = ModuleManifestValidator.Validate([null!], DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M000");
    }

    [Theory]
    [InlineData("Task")]
    [InlineData("1task")]
    [InlineData("task-module")]
    [InlineData("core..platform")]
    [InlineData("core.")]
    [InlineData(".core")]
    [InlineData("core.Platform")]
    [InlineData("")]
    public void Validate_reports_invalid_id_as_M001(string id)
    {
        var result = ModuleManifestValidator.Validate([Manifest(id)], DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M001");
    }

    [Fact]
    public void Validate_reports_duplicate_id_as_M002()
    {
        var result = ModuleManifestValidator.Validate(
            [Manifest("dup"), Manifest("dup")],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M002");
    }

    [Fact]
    public void Validate_reports_schema_version_mismatch_as_M003()
    {
        var result = ModuleManifestValidator.Validate(
            [Manifest("task", schemaVersion: 2)],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M003");
    }

    [Fact]
    public void Validate_reports_missing_name_category_version()
    {
        var result = ModuleManifestValidator.Validate(
            [Manifest("task", name: " ", category: "unknown", version: "1.0")],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M004");
        Assert.Contains(result.Errors, e => e.Code == "M005");
        Assert.Contains(result.Errors, e => e.Code == "M006");
    }

    [Fact]
    public void Validate_reports_display_and_nav_section_errors()
    {
        var result = ModuleManifestValidator.Validate(
            [
                Manifest("task", display: new ModuleDisplay { Title = " ", NavSection = "tasks" }),
                Manifest("other", display: new ModuleDisplay { Title = "Other", NavSection = "Not a section" }),
            ],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M007");
        Assert.Contains(result.Errors, e => e.Code == "M008");
    }

    [Fact]
    public void Validate_reports_activation_errors_for_company_flag()
    {
        var result = ModuleManifestValidator.Validate(
            [
                Manifest(
                    "task",
                    activation: new ModuleActivation
                    {
                        Mode = ModuleManifestVocabulary.ActivationCompanyFlag,
                        DefaultEnabled = true,
                        TogglePermission = null,
                    }),
                Manifest(
                    "other",
                    activation: new ModuleActivation
                    {
                        Mode = ModuleManifestVocabulary.ActivationCompanyFlag,
                        DefaultEnabled = false,
                        TogglePermission = "settings.unknown",
                    }),
                Manifest("badmode", activation: new ModuleActivation { Mode = "sometimes" }),
            ],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M009");
        Assert.Contains(result.Errors, e => e.Code == "M010");
        Assert.Contains(result.Errors, e => e.Code == "M022");
        Assert.Contains(result.Errors, e => e.Code == "M023");
    }

    [Fact]
    public void Validate_reports_schema_posting_and_uninstall_errors()
    {
        var result = ModuleManifestValidator.Validate(
            [
                Manifest("task", postingContract: "", uninstallPolicy: "drop_everything") with { Schema = null! },
                Manifest("other", postingContract: "Tasks -> Accounting"),
            ],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M011");
        Assert.Contains(result.Errors, e => e.Code == "M012");
        Assert.Contains(result.Errors, e => e.Code == "M013");
        Assert.Contains(result.Errors, e => e.Code == "M014");
    }

    [Fact]
    public void Validate_accepts_posting_contract_marker_and_rejects_unknown_permission()
    {
        var ok = ModuleManifestValidator.Validate(
            [Manifest("task", postingContract: "Tasks -> Engines.Posting (SourceType=TaskDirectCost)", permissions: ["task.view"])],
            DefaultOptions);
        Assert.True(ok.IsValid);

        var bad = ModuleManifestValidator.Validate(
            [Manifest("task", permissions: ["task.view", "task.unknown"])],
            DefaultOptions);
        Assert.Contains(bad.Errors, e => e.Code == "M016");
    }

    [Fact]
    public void Validate_reports_self_and_unregistered_dependencies()
    {
        var result = ModuleManifestValidator.Validate(
            [
                Manifest("task", dependsOn: ["task"]),
                Manifest("other", dependsOn: ["missing"]),
            ],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M015");
        Assert.Contains(result.Errors, e => e.Code == "M024");
    }

    [Fact]
    public void Validate_reports_cycle_with_path_as_M025()
    {
        var result = ModuleManifestValidator.Validate(
            [
                Manifest("alpha", dependsOn: ["beta"]),
                Manifest("beta", dependsOn: ["alpha"]),
            ],
            DefaultOptions);

        var cycle = Assert.Single(result.Errors, e => e.Code == "M025");
        Assert.Contains("alpha", cycle.Message);
        Assert.Contains("beta", cycle.Message);
        Assert.Contains("->", cycle.Message);
    }

    [Fact]
    public void Validate_checks_migration_path_shape()
    {
        var bad = ModuleManifestValidator.Validate(
            [Manifest("task", migrations: ["migrations/2026-05-19-task.sql"])],
            DefaultOptions);
        Assert.Contains(bad.Errors, e => e.Code == "M021");

        var good = ModuleManifestValidator.Validate(
            [Manifest("task", migrations: ["deploy/migrations/2026-05-19-task.sql"])],
            DefaultOptions);
        Assert.True(good.IsValid);
    }

    [Fact]
    public void Validate_checks_nav_contributions()
    {
        var result = ModuleManifestValidator.Validate(
            [
                Manifest(
                    "task",
                    activation: CompanyFlag(),
                    nav:
                    [
                        new ModuleNavContribution { Section = "tasks", Title = "Tasks", Href = "tasks", ModuleKey = null },
                        new ModuleNavContribution { Section = "Nope", Title = " ", Href = "", ModuleKey = "task" },
                    ]),
                Manifest(
                    "corex",
                    category: "core",
                    activation: AlwaysOn(),
                    nav:
                    [
                        new ModuleNavContribution { Section = "dashboard", Title = "Core", Href = "core", ModuleKey = "other" },
                    ]),
            ],
            DefaultOptions);

        Assert.Contains(result.Errors, e => e.Code == "M017");
        Assert.Contains(result.Errors, e => e.Code == "M019");
        Assert.Contains(result.Errors, e => e.Code == "M020");
        Assert.Contains(result.Errors, e => e.Code == "M018");
    }

    [Fact]
    public void Version_parses_three_segments_and_compares()
    {
        Assert.True(ModuleManifestVersion.TryParse(" 1.2.3 ", out var parsed));
        Assert.Equal(new ModuleManifestVersion(1, 2, 3), parsed);
        Assert.False(ModuleManifestVersion.TryParse("1.2", out _));
        Assert.False(ModuleManifestVersion.TryParse("v1.2.3", out _));
        Assert.False(ModuleManifestVersion.TryParse("1.2.3.4", out _));
        Assert.False(ModuleManifestVersion.TryParse(null, out _));

        Assert.True(new ModuleManifestVersion(1, 2, 3).CompareTo(new ModuleManifestVersion(1, 10, 0)) < 0);
        Assert.True(new ModuleManifestVersion(2, 0, 0).CompareTo(new ModuleManifestVersion(1, 9, 9)) > 0);
        Assert.Equal("1.2.3", parsed.ToString());
    }

    [Fact]
    public void Registry_throws_validation_exception_and_exposes_lookup()
    {
        var exception = Assert.Throws<ModuleManifestValidationException>(
            () => new ModuleRegistry([new Descriptor(Manifest("bad id"))], DefaultOptions));
        Assert.Contains(exception.Errors, e => e.Code == "M001");

        var registry = new ModuleRegistry(
            [new Descriptor(Manifest("core.platform", category: "core", activation: AlwaysOn())), new Descriptor(Manifest("task"))],
            DefaultOptions);

        Assert.Equal(2, registry.Modules.Count);
        Assert.Equal("core.platform", registry.Modules[0].Id);
        Assert.True(registry.IsRegistered("task"));
        Assert.True(registry.TryGet("task", out var manifest));
        Assert.Equal("task", manifest.Id);
        Assert.Equal("task", registry.GetRequired("task").Id);
        Assert.Throws<KeyNotFoundException>(() => registry.GetRequired("missing"));
        Assert.False(registry.TryGet(null, out _));
    }

    [Fact]
    public async Task Synchronizer_syncs_every_manifest_in_registry_order_and_forwards_flag()
    {
        var store = new FakeManifestStore();
        var registry = new ModuleRegistry(
            [
                new Descriptor(Manifest("task", dependsOn: ["core.platform"], version: "1.1.0")),
                new Descriptor(Manifest("core.platform", category: "core", activation: AlwaysOn(), version: "1.0.0")),
            ],
            DefaultOptions);
        var synchronizer = new ModuleManifestSynchronizer(store, registry);

        var report = await synchronizer.SyncAsync(allowDowngrade: true, CancellationToken.None);

        Assert.Equal(["core.platform", "task"], store.SyncedKeys.ToArray());
        Assert.True(store.LastAllowDowngrade);
        Assert.Equal(2, report.Results.Count);
        Assert.Equal(1, report.Inserted);
        Assert.Equal(1, report.Unchanged);
        Assert.NotEqual(default, report.SyncedAtUtc);
    }

    [Fact]
    public async Task Synchronizer_propagates_downgrade_refusal()
    {
        var store = new FakeManifestStore { ThrowOnKey = "task" };
        var registry = new ModuleRegistry([new Descriptor(Manifest("task"))], DefaultOptions);
        var synchronizer = new ModuleManifestSynchronizer(store, registry);

        await Assert.ThrowsAsync<ModuleManifestDowngradeException>(
            () => synchronizer.SyncAsync(allowDowngrade: false, CancellationToken.None));
    }

    [Fact]
    public async Task Bootstrapper_invokes_manifest_synchronizer_and_reports_count()
    {
        var repository = new InMemoryMetadataRepository();
        var metadataService = new PlatformMetadataService(repository);
        var store = new FakeManifestStore();
        var registry = new ModuleRegistry(
            [new Descriptor(new CorePlatformModuleManifest().Manifest)],
            new ModuleManifestValidationOptions
            {
                KnownPermissions = new HashSet<string>(StringComparer.Ordinal)
                {
                    "settings.modules.toggle",
                    "settings.permissions.view",
                    "settings.permissions.assign",
                },
            });
        var bootstrapper = new PlatformCoreBootstrapper(
            repository,
            metadataService,
            new ModuleManifestSynchronizer(store, registry),
            allowManifestDowngrade: true);

        var report = await bootstrapper.BootstrapAsync(CancellationToken.None);

        Assert.Equal(1, report.ManifestModulesSynced);
        Assert.Equal(["core.platform"], store.SyncedKeys.ToArray());
        Assert.True(store.LastAllowDowngrade);
        Assert.Equal(CitusPlatformKernel.GetBuiltInModules().Count, report.ModulesSeeded);
    }

    private static ModuleActivation AlwaysOn() => new()
    {
        Mode = ModuleManifestVocabulary.ActivationAlwaysOn,
        DefaultEnabled = true,
        TogglePermission = null,
    };

    private static ModuleActivation CompanyFlag() => new()
    {
        Mode = ModuleManifestVocabulary.ActivationCompanyFlag,
        DefaultEnabled = false,
        TogglePermission = "settings.modules.toggle",
    };

    private static ModuleManifestV1 Manifest(
        string id,
        int schemaVersion = 1,
        string name = "Module",
        string category = "business",
        string version = "1.0.0",
        ModuleDisplay? display = null,
        IReadOnlyList<string>? dependsOn = null,
        ModuleActivation? activation = null,
        ModuleSchema? schema = null,
        IReadOnlyList<string>? migrations = null,
        IReadOnlyList<string>? permissions = null,
        IReadOnlyList<ModuleNavContribution>? nav = null,
        string postingContract = "none",
        string uninstallPolicy = "block_if_data_exists") => new()
    {
        SchemaVersion = schemaVersion,
        Id = id,
        Name = name,
        Description = "desc",
        Category = category,
        Version = version,
        Display = display ?? new ModuleDisplay { Title = "Module", NavSection = "tasks" },
        DependsOn = dependsOn ?? Array.Empty<string>(),
        Activation = activation ?? CompanyFlag(),
        Schema = schema ?? new ModuleSchema { Migrations = migrations ?? Array.Empty<string>() },
        Permissions = permissions ?? Array.Empty<string>(),
        Entities = Array.Empty<string>(),
        NavContributions = nav ?? Array.Empty<ModuleNavContribution>(),
        PostingContract = postingContract,
        ExtensionPoints = Array.Empty<string>(),
        UninstallPolicy = uninstallPolicy,
    };

    private sealed class Descriptor(ModuleManifestV1 manifest) : IModuleManifest
    {
        public ModuleManifestV1 Manifest { get; } = manifest;
    }

    private sealed class FakeManifestStore : IModuleManifestStore
    {
        public List<string> SyncedKeys { get; } = [];

        public bool LastAllowDowngrade { get; private set; }

        public string? ThrowOnKey { get; init; }

        public Task<ManifestNodeSyncResult> SyncManifestNodeAsync(
            ModuleManifestV1 manifest,
            bool allowDowngrade,
            CancellationToken cancellationToken)
        {
            LastAllowDowngrade = allowDowngrade;
            if (ThrowOnKey == manifest.Id)
            {
                throw new ModuleManifestDowngradeException(manifest.Id, "9.9.9", manifest.Version);
            }

            SyncedKeys.Add(manifest.Id);
            var outcome = manifest.Id == "core.platform" ? ManifestNodeOutcome.Inserted : ManifestNodeOutcome.Unchanged;
            return Task.FromResult(new ManifestNodeSyncResult(manifest.Id, manifest.Version, null, outcome));
        }

        public Task<IReadOnlyList<ModuleManifestNodeSummary>> ListManifestNodesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModuleManifestNodeSummary>>(Array.Empty<ModuleManifestNodeSummary>());
    }

    private sealed class InMemoryMetadataRepository : IPlatformMetadataRepository
    {
        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UpsertModuleAsync(PlatformModuleManifest moduleManifest, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<PlatformModuleManifest>> ListModulesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PlatformModuleManifest>>(Array.Empty<PlatformModuleManifest>());

        public Task UpsertEntityAsync(CoreEntityDefinition entityDefinition, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<CoreEntityDefinition?> GetEntityAsync(string entityName, CancellationToken cancellationToken) =>
            Task.FromResult<CoreEntityDefinition?>(null);

        public Task<IReadOnlyList<CoreEntityDefinition>> ListEntitiesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CoreEntityDefinition>>(Array.Empty<CoreEntityDefinition>());
    }
}

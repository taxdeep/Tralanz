using Citus.Modules.Tasks.Application.ModuleManifests;
using Citus.Platform.Core.ModuleManifests;
using Citus.Platform.Core.Modules;
using Modules.Company.FeatureManagement;
using Modules.CompanyAccess.Memberships;
using SharedKernel.Identity;

namespace Tests.Platform;

public class ModuleManifestActivationTests
{
    private static readonly CompanyId CompanyA = CompanyId.FromOrdinal(1);
    private static readonly UserId OwnerId = UserId.FromOrdinal(7);

    [Fact]
    public void ManifestCatalog_exposes_only_company_flag_modules()
    {
        var catalog = new ManifestCompanyModuleCatalog(BuildRegistry());

        Assert.Equal(["task", "report"], catalog.Options.Select(o => o.Key).ToArray());
        Assert.Equal(["task", "report"], catalog.KnownKeys);
        Assert.True(catalog.IsKnown("task"));
        Assert.True(catalog.IsKnown(" REPORT "));
        Assert.False(catalog.IsKnown("core.company"));
        Assert.False(catalog.IsKnown("missing"));
        Assert.False(catalog.IsKnown(null!));

        var task = catalog.FindManifest(" TASK ");
        Assert.NotNull(task);
        Assert.Equal("task", task!.Id);
        Assert.Null(catalog.FindManifest("core.company"));
        Assert.Null(catalog.FindManifest(null!));
        Assert.Equal("task", catalog.NormalizeKey("  TASK  "));
        Assert.Throws<InvalidOperationException>(() => catalog.NormalizeKey("core.company"));
    }

    [Fact]
    public void Production_manifests_validate_against_real_permission_catalog()
    {
        var registry = new ModuleRegistry(
            [
                new CorePlatformModuleManifest(),
                new CoreCompanyModuleManifest(),
                new CoreJobsModuleManifest(),
                new CoreExtensionModuleManifest(),
                new TaskModuleManifest(),
            ],
            new ModuleManifestValidationOptions
            {
                KnownPermissions = CompanyMembershipPermissionCatalog.KnownTokens.ToHashSet(StringComparer.Ordinal),
            });

        Assert.Equal(5, registry.Modules.Count);
        Assert.Equal("core.platform", registry.Modules[0].Id);

        var catalog = new ManifestCompanyModuleCatalog(registry);
        Assert.Equal(["task"], catalog.Options.Select(o => o.Key).ToArray());
        Assert.Equal("task", catalog.NormalizeKey("Task"));

        // P2.0 settings permission tokens must be known to the catalog so the
        // Owner preset (AllTokens) automatically receives them.
        foreach (var token in new[]
                 {
                     "settings.custom_fields.view",
                     "settings.custom_fields.manage",
                     "settings.jobs.view",
                     "settings.jobs.manage",
                     "settings.api_keys.view",
                     "settings.api_keys.manage",
                     "settings.webhooks.view",
                     "settings.webhooks.manage",
                     "settings.imports.view",
                     "settings.imports.manage",
                 })
        {
            Assert.Contains(token, CompanyMembershipPermissionCatalog.KnownTokens);
        }
    }

    [Fact]
    public async Task Enable_is_blocked_when_manifest_migration_is_missing()
    {
        var store = new FakeStore();
        var reader = new FakeMigrationReader { Missing = ["deploy/migrations/2026-05-19-task.sql"] };
        var workflow = BuildWorkflow(store, reader);

        var ex = await Assert.ThrowsAsync<ModuleActivationBlockedException>(() =>
            workflow.SetEnabledFromSysAdminAsync(CompanyA, "task", enabled: true, reason: "test", sysAdminAccountId: null, CancellationToken.None));

        Assert.Equal("task", ex.ModuleKey);
        Assert.Contains(ex.Reasons, r => r.Contains("deploy/migrations/2026-05-19-task.sql"));
        Assert.Equal(0, store.SetEnabledCalls);
    }

    [Fact]
    public async Task Enable_is_allowed_when_migrations_are_recorded()
    {
        var store = new FakeStore();
        var reader = new FakeMigrationReader();
        var workflow = BuildWorkflow(store, reader);

        await workflow.SetEnabledFromSysAdminAsync(CompanyA, "task", enabled: true, reason: "test", sysAdminAccountId: null, CancellationToken.None);

        Assert.Equal(1, store.SetEnabledCalls);
        Assert.Equal("task", store.LastSetModuleKey);
        Assert.Equal("sysadmin", store.LastSetActorType);
        Assert.Equal(["deploy/migrations/2026-05-19-task.sql"], reader.LastRequested!);
    }

    [Fact]
    public async Task Enable_skips_migration_gate_when_tracking_table_is_absent()
    {
        var store = new FakeStore();
        var reader = new FakeMigrationReader { Missing = null };
        var workflow = BuildWorkflow(store, reader);

        await workflow.SetEnabledFromSysAdminAsync(CompanyA, "task", enabled: true, reason: "test", sysAdminAccountId: null, CancellationToken.None);

        Assert.Equal(1, store.SetEnabledCalls);
    }

    [Fact]
    public async Task Enable_is_blocked_when_company_flag_dependency_is_disabled()
    {
        var store = new FakeStore();
        var workflow = BuildWorkflow(store, new FakeMigrationReader());

        var ex = await Assert.ThrowsAsync<ModuleActivationBlockedException>(() =>
            workflow.SetEnabledFromSysAdminAsync(CompanyA, "report", enabled: true, reason: "test", sysAdminAccountId: null, CancellationToken.None));

        Assert.Contains(ex.Reasons, r => r.Contains("'task'"));
        Assert.Equal(0, store.SetEnabledCalls);
    }

    [Fact]
    public async Task Enable_is_allowed_once_dependency_is_enabled_in_the_same_company()
    {
        var store = new FakeStore();
        store.SetState(CompanyA, "task", true);
        var workflow = BuildWorkflow(store, new FakeMigrationReader());

        await workflow.SetEnabledFromSysAdminAsync(CompanyA, "report", enabled: true, reason: "test", sysAdminAccountId: null, CancellationToken.None);

        Assert.Equal(1, store.SetEnabledCalls);
        Assert.Equal("report", store.LastSetModuleKey);
    }

    [Fact]
    public async Task Enable_dependency_must_hold_per_company()
    {
        var store = new FakeStore();
        store.SetState(CompanyId.FromOrdinal(2), "task", true);
        var workflow = BuildWorkflow(store, new FakeMigrationReader());

        await Assert.ThrowsAsync<ModuleActivationBlockedException>(() =>
            workflow.SetEnabledFromSysAdminAsync(CompanyA, "report", enabled: true, reason: "test", sysAdminAccountId: null, CancellationToken.None));
    }

    [Fact]
    public async Task Disable_is_blocked_when_probe_reports_business_data()
    {
        var store = new FakeStore();
        store.SetState(CompanyA, "task", true);
        var probe = new FakeProbe("task", hasData: true);
        var workflow = BuildWorkflow(store, new FakeMigrationReader(), probes: [probe]);

        var ex = await Assert.ThrowsAsync<ModuleActivationBlockedException>(() =>
            workflow.SetEnabledFromSysAdminAsync(CompanyA, "task", enabled: false, reason: "test", sysAdminAccountId: null, CancellationToken.None));

        Assert.Equal("task", ex.ModuleKey);
        Assert.Contains(ex.Reasons, r => r.Contains("business data"));
        Assert.Equal(0, store.SetEnabledCalls);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task Disable_is_allowed_when_probe_reports_no_data_and_probes_are_keyed_by_module()
    {
        var store = new FakeStore();
        store.SetState(CompanyA, "task", true);
        var taskProbe = new FakeProbe("task", hasData: false);
        var otherProbe = new FakeProbe("report", hasData: true);
        var workflow = BuildWorkflow(store, new FakeMigrationReader(), probes: [taskProbe, otherProbe]);

        await workflow.SetEnabledFromSysAdminAsync(CompanyA, "task", enabled: false, reason: "test", sysAdminAccountId: null, CancellationToken.None);

        Assert.Equal(1, store.SetEnabledCalls);
        Assert.Equal(1, taskProbe.Calls);
        Assert.Equal(0, otherProbe.Calls);
    }

    [Fact]
    public async Task Owner_toggle_is_gated_the_same_way()
    {
        var store = new FakeStore();
        store.SetState(CompanyA, "task", true);
        var workflow = BuildWorkflow(store, new FakeMigrationReader(), probes: [new FakeProbe("task", hasData: true)]);

        await Assert.ThrowsAsync<ModuleActivationBlockedException>(() =>
            workflow.SetEnabledFromOwnerAsync(CompanyA, "task", enabled: false, reason: "owner", OwnerId, CancellationToken.None));

        Assert.Equal(0, store.SetEnabledCalls);
    }

    [Fact]
    public async Task List_attaches_manifest_dependencies()
    {
        var store = new FakeStore();
        var workflow = BuildWorkflow(store, new FakeMigrationReader());

        var rows = await workflow.ListAsync(CompanyA, CancellationToken.None);

        var task = Assert.Single(rows, r => r.ModuleKey == "task");
        Assert.Equal(["core.company", "core.platform"], task.DependsOn.ToArray());
    }

    private static ModuleRegistry BuildRegistry()
    {
        var options = new ModuleManifestValidationOptions
        {
            KnownPermissions = new HashSet<string>(StringComparer.Ordinal)
            {
                "settings.modules.toggle",
                "task.view",
            },
        };

        return new ModuleRegistry(
            [
                new StaticManifest(Manifest("core.company", "core", "always_on", null, null, "company", [])),
                new StaticManifest(Manifest("task", "business", "company_flag", "settings.modules.toggle", "deploy/migrations/2026-05-19-task.sql", "task", ["core.company"])),
                new StaticManifest(Manifest("report", "business", "company_flag", "settings.modules.toggle", null, "report", ["task"])),
            ],
            options);
    }

    private static CompanyModuleFlagWorkflow BuildWorkflow(
        ICompanyModuleFlagStore store,
        ISchemaMigrationStatusReader? reader,
        IReadOnlyList<IModuleDataProbe>? probes = null) =>
        new(store, new ManifestCompanyModuleCatalog(BuildRegistry()), reader, probes, static () => DateTimeOffset.UtcNow);

    private static ModuleManifestV1 Manifest(
        string id,
        string category,
        string activationMode,
        string? togglePermission,
        string? migration,
        string name,
        IReadOnlyList<string> dependsOn) => new()
    {
        SchemaVersion = 1,
        Id = id,
        Name = name,
        Description = "desc",
        Category = category,
        Version = "1.0.0",
        Display = new ModuleDisplay { Title = name, NavSection = id == "core.company" ? "settings" : "tasks" },
        DependsOn = dependsOn,
        Activation = new ModuleActivation
        {
            Mode = activationMode,
            DefaultEnabled = activationMode == "always_on",
            TogglePermission = togglePermission,
        },
        Schema = new ModuleSchema
        {
            Migrations = migration is null ? [] : [migration],
        },
        Permissions = id == "core.company" ? [] : ["task.view"],
        PostingContract = "none",
        UninstallPolicy = "block_if_data_exists",
    };

    private sealed class StaticManifest(ModuleManifestV1 manifest) : IModuleManifest
    {
        public ModuleManifestV1 Manifest { get; } = manifest;
    }

    private sealed class FakeMigrationReader : ISchemaMigrationStatusReader
    {
        public IReadOnlyList<string>? Missing { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string>? LastRequested { get; private set; }

        public Task<IReadOnlyList<string>?> FindMissingAsync(
            IReadOnlyList<string> migrationFiles,
            CancellationToken cancellationToken)
        {
            LastRequested = migrationFiles;
            return Task.FromResult(Missing);
        }
    }

    private sealed class FakeProbe(string moduleKey, bool hasData) : IModuleDataProbe
    {
        public string ModuleKey { get; } = moduleKey;

        public int Calls { get; private set; }

        public Task<bool> HasBusinessDataAsync(CompanyId companyId, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(hasData);
        }
    }

    private sealed class FakeStore : ICompanyModuleFlagStore
    {
        private readonly Dictionary<(CompanyId, string), bool> _state = new();

        public int SetEnabledCalls { get; private set; }

        public string? LastSetModuleKey { get; private set; }

        public string? LastSetActorType { get; private set; }

        public void SetState(CompanyId companyId, string moduleKey, bool enabled) =>
            _state[(companyId, moduleKey)] = enabled;

        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<CompanyModuleFlagSummary>> ListAsync(
            CompanyId companyId,
            CancellationToken cancellationToken)
        {
            var rows = new[] { ("task", "Task", "depends core.company, core.platform"), ("report", "Report", "depends task") }
                .Select(row => new CompanyModuleFlagSummary(
                    companyId,
                    row.Item1,
                    row.Item1,
                    row.Item3,
                    _state.TryGetValue((companyId, row.Item1), out var enabled) && enabled,
                    UpdatedAtUtc: null,
                    UpdatedByUserId: null)
                {
                    DependsOn = row.Item1 == "task" ? ["core.company", "core.platform"] : ["task"],
                })
                .ToArray();
            return Task.FromResult<IReadOnlyList<CompanyModuleFlagSummary>>(rows);
        }

        public Task<bool> IsEnabledAsync(CompanyId companyId, string moduleKey, CancellationToken cancellationToken) =>
            Task.FromResult(_state.TryGetValue((companyId, moduleKey), out var enabled) && enabled);

        public Task<CompanyModuleFlagUpdateResult> SetEnabledAsync(
            CompanyId companyId,
            string moduleKey,
            bool enabled,
            string reason,
            string actorType,
            UserId? actorUserId,
            bool forceAuditOnNoChange,
            CancellationToken cancellationToken)
        {
            SetEnabledCalls++;
            LastSetModuleKey = moduleKey;
            LastSetActorType = actorType;
            _state[(companyId, moduleKey)] = enabled;
            var summary = new CompanyModuleFlagSummary(
                companyId,
                moduleKey,
                moduleKey,
                "desc",
                enabled,
                DateTimeOffset.UtcNow,
                actorUserId);
            return Task.FromResult(new CompanyModuleFlagUpdateResult(summary, Changed: true, reason));
        }
    }
}

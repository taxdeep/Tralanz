using System.Collections.Concurrent;
using Citus.Platform.Core.Modules;
using Microsoft.Extensions.Logging;

namespace Modules.Company.FeatureManagement;

public sealed class CompanyModuleFlagWorkflow : ICompanyModuleFlagWorkflow
{
    // Short TTL: the gate is hot-path on every business API call once
    // Task / future modules wire in. 60 s keeps the DB read cost flat
    // without making toggles take "noticeable" effect — a SysAdmin who
    // flips a switch waits at most one TTL window for the API to start
    // returning 404. Write-side invalidate makes this near-instant
    // within the same process.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly ICompanyModuleFlagStore _store;
    private readonly ICompanyModuleCatalog _catalog;
    private readonly ISchemaMigrationStatusReader? _migrationStatus;
    private readonly IReadOnlyList<IModuleDataProbe> _probes;
    private readonly ILogger<CompanyModuleFlagWorkflow>? _logger;
    private readonly ConcurrentDictionary<CacheKey, CacheEntry> _cache = new();
    private readonly Func<DateTimeOffset> _now;

    public CompanyModuleFlagWorkflow(ICompanyModuleFlagStore store)
        : this(store, CompanyModuleFlagCatalog.Static, null, Array.Empty<IModuleDataProbe>(), static () => DateTimeOffset.UtcNow, null)
    {
    }

    // Test seam: injectable clock so unit tests can advance time
    // without sleeping.
    public CompanyModuleFlagWorkflow(
        ICompanyModuleFlagStore store,
        Func<DateTimeOffset> nowProvider)
        : this(store, CompanyModuleFlagCatalog.Static, null, Array.Empty<IModuleDataProbe>(), nowProvider, null)
    {
    }

    // DI constructor: manifest-driven catalog + activation gates.
    public CompanyModuleFlagWorkflow(
        ICompanyModuleFlagStore store,
        ICompanyModuleCatalog catalog,
        ISchemaMigrationStatusReader migrationStatus,
        IEnumerable<IModuleDataProbe> probes,
        ILogger<CompanyModuleFlagWorkflow> logger)
        : this(store, catalog, migrationStatus, probes, static () => DateTimeOffset.UtcNow, logger)
    {
    }

    public CompanyModuleFlagWorkflow(
        ICompanyModuleFlagStore store,
        ICompanyModuleCatalog catalog,
        ISchemaMigrationStatusReader? migrationStatus,
        IEnumerable<IModuleDataProbe>? probes,
        Func<DateTimeOffset> nowProvider,
        ILogger<CompanyModuleFlagWorkflow>? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _migrationStatus = migrationStatus;
        _probes = (probes ?? Array.Empty<IModuleDataProbe>())
            .Where(static probe => probe is not null)
            .ToArray();
        _now = nowProvider ?? throw new ArgumentNullException(nameof(nowProvider));
        _logger = logger;
    }

    public IReadOnlyList<CompanyModuleFlagOption> GetAvailableModules() => _catalog.Options;

    public Task<IReadOnlyList<CompanyModuleFlagSummary>> ListAsync(
        CompanyId companyId,
        CancellationToken cancellationToken)
    {
        if (companyId.Value is null)
        {
            throw new InvalidOperationException("Company context is required to list module flags.");
        }

        return _store.ListAsync(companyId, cancellationToken);
    }

    public async Task<bool> IsEnabledAsync(
        CompanyId companyId,
        string moduleKey,
        CancellationToken cancellationToken)
    {
        if (companyId.Value is null)
        {
            throw new InvalidOperationException("Company context is required to check a module flag.");
        }

        // Unknown keys are always "off" — we never want to accidentally
        // open a gate for a typo'd module key.
        if (!_catalog.IsKnown(moduleKey))
        {
            return false;
        }

        var normalized = _catalog.NormalizeKey(moduleKey);
        var cacheKey = new CacheKey(companyId, normalized);
        var now = _now();

        if (_cache.TryGetValue(cacheKey, out var entry) && entry.ExpiresAtUtc > now)
        {
            return entry.Enabled;
        }

        var enabled = await _store.IsEnabledAsync(companyId, normalized, cancellationToken);
        _cache[cacheKey] = new CacheEntry(enabled, now + CacheTtl);
        return enabled;
    }

    public async Task<CompanyModuleFlagUpdateResult> SetEnabledFromSysAdminAsync(
        CompanyId companyId,
        string moduleKey,
        bool enabled,
        string reason,
        UserId? sysAdminAccountId,
        CancellationToken cancellationToken)
    {
        if (companyId.Value is null)
        {
            throw new InvalidOperationException("Company context is required to set a module flag.");
        }

        var normalized = _catalog.NormalizeKey(moduleKey);
        await EnsureToggleAllowedAsync(companyId, normalized, enabled, cancellationToken);

        var normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? $"SysAdmin set module '{normalized}' enabled={enabled}."
            : reason.Trim();

        var result = await _store.SetEnabledAsync(
            companyId,
            normalized,
            enabled,
            normalizedReason,
            actorType: "sysadmin",
            actorUserId: sysAdminAccountId,
            forceAuditOnNoChange: false,
            cancellationToken);

        // Eager invalidation so a freshly toggled value is visible
        // inside the same process before the TTL would have refreshed.
        _cache[new CacheKey(companyId, normalized)] = new CacheEntry(
            result.Flag.Enabled,
            _now() + CacheTtl);

        return result;
    }

    public async Task<CompanyModuleFlagUpdateResult> SetEnabledFromOwnerAsync(
        CompanyId companyId,
        string moduleKey,
        bool enabled,
        string reason,
        UserId actorUserId,
        CancellationToken cancellationToken)
    {
        if (companyId.Value is null)
        {
            throw new InvalidOperationException("Company context is required to set a module flag.");
        }
        if (actorUserId.Value is null)
        {
            throw new InvalidOperationException("Actor user id is required for the business-side toggle.");
        }

        var normalized = _catalog.NormalizeKey(moduleKey);
        await EnsureToggleAllowedAsync(companyId, normalized, enabled, cancellationToken);

        var normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? $"Owner set module '{normalized}' enabled={enabled}."
            : reason.Trim();

        var result = await _store.SetEnabledAsync(
            companyId,
            normalized,
            enabled,
            normalizedReason,
            actorType: "user",
            actorUserId: actorUserId,
            forceAuditOnNoChange: false,
            cancellationToken);

        _cache[new CacheKey(companyId, normalized)] = new CacheEntry(
            result.Flag.Enabled,
            _now() + CacheTtl);

        return result;
    }

    private async Task EnsureToggleAllowedAsync(
        CompanyId companyId,
        string normalizedKey,
        bool enabling,
        CancellationToken cancellationToken)
    {
        var manifest = _catalog.FindManifest(normalizedKey);
        if (manifest is null)
        {
            // Legacy static catalog (no manifest metadata): no gates to apply.
            return;
        }

        var reasons = new List<string>();

        if (enabling)
        {
            foreach (var dependency in manifest.DependsOn)
            {
                // Only company_flag dependencies are gated; always_on and
                // policy_table dependencies are satisfied by definition.
                if (!_catalog.IsKnown(dependency))
                {
                    continue;
                }

                var dependencyKey = _catalog.NormalizeKey(dependency);
                if (!await _store.IsEnabledAsync(companyId, dependencyKey, cancellationToken))
                {
                    reasons.Add($"Requires module '{dependencyKey}' to be enabled first.");
                }
            }

            await CollectMissingMigrationReasonsAsync(manifest, reasons, cancellationToken);
        }
        else
        {
            foreach (var probe in _probes)
            {
                if (!string.Equals(probe.ModuleKey, manifest.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                if (await probe.HasBusinessDataAsync(companyId, cancellationToken))
                {
                    reasons.Add($"Module '{manifest.Id}' still has business data and cannot be disabled.");
                }
            }
        }

        if (reasons.Count > 0)
        {
            throw new ModuleActivationBlockedException(manifest.Id, reasons);
        }
    }

    private async Task CollectMissingMigrationReasonsAsync(
        ModuleManifestV1 manifest,
        List<string> reasons,
        CancellationToken cancellationToken)
    {
        if (manifest.Schema.Migrations.Count == 0 || _migrationStatus is null)
        {
            return;
        }

        var missing = await _migrationStatus.FindMissingAsync(manifest.Schema.Migrations, cancellationToken);
        if (missing is null)
        {
            _logger?.LogWarning(
                "schema_migrations table is unavailable; skipping migration gate for module '{ModuleId}'.",
                manifest.Id);
            return;
        }

        foreach (var migration in missing)
        {
            reasons.Add($"Migration '{migration}' is not recorded in schema_migrations.");
        }
    }

    private readonly record struct CacheKey(CompanyId CompanyId, string ModuleKey);

    private readonly record struct CacheEntry(bool Enabled, DateTimeOffset ExpiresAtUtc);
}

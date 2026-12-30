using Citus.Platform.Core.Abstractions;

namespace Citus.Platform.Core.Modules;

public sealed record class ModuleManifestSyncReport(
    IReadOnlyList<ManifestNodeSyncResult> Results,
    DateTimeOffset SyncedAtUtc)
{
    public int Inserted => Results.Count(static r => r.Outcome == ManifestNodeOutcome.Inserted);

    public int Updated => Results.Count(static r => r.Outcome == ManifestNodeOutcome.Updated);

    public int Unchanged => Results.Count(static r => r.Outcome == ManifestNodeOutcome.Unchanged);
}

/// <summary>
/// Synchronises the in-memory <see cref="ModuleRegistry"/> into the
/// <c>platform_modules</c> metadata table. Only invoked by the SysAdmin
/// bootstrapping path (never by Accounting.Api, which validates locally but
/// must not write platform metadata).
/// </summary>
public sealed class ModuleManifestSynchronizer(
    IModuleManifestStore store,
    ModuleRegistry registry)
{
    public async Task<ModuleManifestSyncReport> SyncAsync(
        bool allowDowngrade,
        CancellationToken cancellationToken)
    {
        var results = new List<ManifestNodeSyncResult>(registry.Modules.Count);
        foreach (var manifest in registry.Modules)
        {
            var result = await store.SyncManifestNodeAsync(manifest, allowDowngrade, cancellationToken);
            results.Add(result);
        }

        return new ModuleManifestSyncReport(results, DateTimeOffset.UtcNow);
    }
}

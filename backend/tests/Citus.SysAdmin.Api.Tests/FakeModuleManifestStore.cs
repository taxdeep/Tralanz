using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Modules;

namespace Citus.SysAdmin.Api.Tests;

/// <summary>
/// In-memory <see cref="IModuleManifestStore"/> so host-level contract tests
/// can boot the SysAdmin API without a live PostgreSQL while still exercising
/// the manifest synchronisation path.
/// </summary>
internal sealed class FakeModuleManifestStore : IModuleManifestStore
{
    private readonly Dictionary<string, ModuleManifestV1> _nodes = new(StringComparer.Ordinal);

    public Task<ManifestNodeSyncResult> SyncManifestNodeAsync(
        ModuleManifestV1 manifest,
        bool allowDowngrade,
        CancellationToken cancellationToken)
    {
        _nodes.TryGetValue(manifest.Id, out var existing);
        if (existing is null)
        {
            _nodes[manifest.Id] = manifest;
            return Task.FromResult(new ManifestNodeSyncResult(manifest.Id, manifest.Version, null, ManifestNodeOutcome.Inserted));
        }

        var previous = existing.Version;
        var outcome = string.Equals(existing.Version, manifest.Version, StringComparison.Ordinal)
            ? ManifestNodeOutcome.Unchanged
            : ManifestNodeOutcome.Updated;
        _nodes[manifest.Id] = manifest;
        return Task.FromResult(new ManifestNodeSyncResult(manifest.Id, manifest.Version, previous, outcome));
    }

    public Task<IReadOnlyList<ModuleManifestNodeSummary>> ListManifestNodesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ModuleManifestNodeSummary>>(
            _nodes.Values
                .OrderBy(static manifest => manifest.Id, StringComparer.Ordinal)
                .Select(static manifest => new ModuleManifestNodeSummary(
                    manifest.Id,
                    manifest.Version,
                    DateTimeOffset.UtcNow,
                    manifest))
                .ToArray());
}

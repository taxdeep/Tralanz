using Citus.Platform.Core.Modules;

namespace Citus.Platform.Core.Abstractions;

/// <summary>
/// Persistence boundary for the declarative manifest nodes stored under
/// <c>platform_modules.json.manifest</c>. Kept separate from
/// <see cref="IPlatformMetadataRepository"/> so legacy metadata writers
/// keep their existing contract.
/// </summary>
public interface IModuleManifestStore
{
    /// <summary>
    /// Inserts or updates only the <c>manifest</c> sub-node for
    /// <paramref name="manifest"/>. Sibling JSON keys owned by SysAdmin metadata
    /// are preserved. When the stored version is higher than the incoming
    /// version and <paramref name="allowDowngrade"/> is false, throws
    /// <see cref="ModuleManifestDowngradeException"/> without writing.
    /// </summary>
    Task<ManifestNodeSyncResult> SyncManifestNodeAsync(
        ModuleManifestV1 manifest,
        bool allowDowngrade,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ModuleManifestNodeSummary>> ListManifestNodesAsync(CancellationToken cancellationToken);
}

public enum ManifestNodeOutcome
{
    Inserted,
    Updated,
    Unchanged,
}

public sealed record class ManifestNodeSyncResult(
    string ModuleKey,
    string Version,
    string? PreviousVersion,
    ManifestNodeOutcome Outcome);

public sealed record class ModuleManifestNodeSummary(
    string ModuleKey,
    string Version,
    DateTimeOffset UpdatedAtUtc,
    ModuleManifestV1? Manifest);

public sealed class ModuleManifestDowngradeException : InvalidOperationException
{
    public ModuleManifestDowngradeException(string moduleKey, string existingVersion, string incomingVersion)
        : base($"Refusing to downgrade module manifest '{moduleKey}' from {existingVersion} to {incomingVersion}. " +
               "Set Platform:AllowManifestDowngrade=true to override explicitly.")
    {
        ModuleKey = moduleKey;
        ExistingVersion = existingVersion;
        IncomingVersion = incomingVersion;
    }

    public string ModuleKey { get; }

    public string ExistingVersion { get; }

    public string IncomingVersion { get; }
}

namespace Citus.Ui.Shared.Platform;

/// <summary>One declared Module Manifest v1 row with its last-synced metadata.</summary>
public sealed record class PlatformModuleManifestSummary
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string ActivationMode { get; init; } = string.Empty;

    public bool DefaultEnabled { get; init; }

    public IReadOnlyList<string> DependsOn { get; init; } = Array.Empty<string>();

    public string PostingContract { get; init; } = string.Empty;

    public string UninstallPolicy { get; init; } = string.Empty;

    public IReadOnlyList<string> NavSections { get; init; } = Array.Empty<string>();

    public string? LastSyncedVersion { get; init; }

    public DateTimeOffset? LastSyncedAtUtc { get; init; }
}

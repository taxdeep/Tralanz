namespace Citus.Platform.Core.Bootstrap;

public sealed record class PlatformBootstrapReport
{
    public required int ModulesSeeded { get; init; }

    public required int EntitiesSeeded { get; init; }

    /// <summary>Number of Manifest v1 nodes synchronised into <c>platform_modules</c> (0 when no synchronizer is wired).</summary>
    public int ManifestModulesSynced { get; init; }

    public required IReadOnlyList<string> ModuleKeys { get; init; }

    public required IReadOnlyList<string> EntityNames { get; init; }

    public DateTimeOffset BootstrappedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

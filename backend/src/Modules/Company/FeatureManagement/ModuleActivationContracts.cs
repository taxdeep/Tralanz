namespace Modules.Company.FeatureManagement;

/// <summary>Raised when a module enable/disable request violates an activation gate.</summary>
public sealed class ModuleActivationBlockedException : InvalidOperationException
{
    public ModuleActivationBlockedException(string moduleKey, IReadOnlyList<string> reasons)
        : base($"Module '{moduleKey}' cannot be toggled: {string.Join(" ", reasons)}")
    {
        ModuleKey = moduleKey;
        Reasons = reasons;
    }

    public string ModuleKey { get; }

    public IReadOnlyList<string> Reasons { get; }
}

/// <summary>
/// Looks up migration filenames in <c>schema_migrations</c>. Returns
/// <c>null</c> when the tracking table is absent (the gate then skips the
/// check and logs a warning instead of blocking every module).
/// </summary>
public interface ISchemaMigrationStatusReader
{
    Task<IReadOnlyList<string>?> FindMissingAsync(
        IReadOnlyList<string> migrationFiles,
        CancellationToken cancellationToken);
}

/// <summary>
/// Per-module probe protecting disable/uninstall when business data exists.
/// Probes are discovered by matching <see cref="ModuleKey"/>.
/// </summary>
public interface IModuleDataProbe
{
    string ModuleKey { get; }

    Task<bool> HasBusinessDataAsync(CompanyId companyId, CancellationToken cancellationToken);
}

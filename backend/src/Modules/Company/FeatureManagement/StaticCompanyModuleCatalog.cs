using Citus.Platform.Core.Modules;

namespace Modules.Company.FeatureManagement;

/// <summary>
/// Backward-compatible catalog backed by the original static
/// <see cref="CompanyModuleFlagCatalog.Options"/>. Used by unit tests and
/// call sites constructed before the manifest runtime is wired.
/// </summary>
public sealed class StaticCompanyModuleCatalog : ICompanyModuleCatalog
{
    private readonly IReadOnlyDictionary<string, CompanyModuleFlagOption> _byKey;

    public StaticCompanyModuleCatalog()
    {
        Options = CompanyModuleFlagCatalog.Options;
        KnownKeys = CompanyModuleFlagCatalog.KnownKeys;
        _byKey = Options.ToDictionary(static option => option.Key, StringComparer.Ordinal);
    }

    public IReadOnlyList<CompanyModuleFlagOption> Options { get; }

    public IReadOnlyList<string> KnownKeys { get; }

    public ModuleManifestV1? FindManifest(string moduleKey) => null;

    public string NormalizeKey(string moduleKey) => CompanyModuleFlagCatalog.NormalizeKey(moduleKey);

    public bool IsKnown(string moduleKey) => CompanyModuleFlagCatalog.IsKnown(moduleKey);
}

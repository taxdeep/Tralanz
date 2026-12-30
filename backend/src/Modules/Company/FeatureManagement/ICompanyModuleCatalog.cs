using Citus.Platform.Core.Modules;

namespace Modules.Company.FeatureManagement;

/// <summary>
/// Company module-flag catalog. Production uses
/// <see cref="ManifestCompanyModuleCatalog"/> generated from the
/// <see cref="ModuleRegistry"/>; callers that still rely on the original
/// static <c>task</c>-only catalog use <see cref="StaticCompanyModuleCatalog"/>.
/// </summary>
public interface ICompanyModuleCatalog
{
    IReadOnlyList<CompanyModuleFlagOption> Options { get; }

    IReadOnlyList<string> KnownKeys { get; }

    ModuleManifestV1? FindManifest(string moduleKey);

    string NormalizeKey(string moduleKey);

    bool IsKnown(string moduleKey);
}

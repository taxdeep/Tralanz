using Citus.Platform.Core.Modules;

namespace Modules.Company.FeatureManagement;

/// <summary>
/// Derives the toggleable company-module catalog from the declarative
/// manifests: every manifest with <c>activation.mode == company_flag</c>
/// becomes one catalog option. Guarantees the API gate, catalog and nav
/// share one declaration source.
/// </summary>
public sealed class ManifestCompanyModuleCatalog : ICompanyModuleCatalog
{
    private readonly ModuleRegistry _registry;
    private readonly IReadOnlyDictionary<string, CompanyModuleFlagOption> _byKey;

    public ManifestCompanyModuleCatalog(ModuleRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));

        var options = registry.Modules
            .Where(static manifest => manifest.Activation.Mode == ModuleManifestVocabulary.ActivationCompanyFlag)
            .Select(static manifest => new CompanyModuleFlagOption(manifest.Id, manifest.Name, manifest.Description))
            .ToArray();

        Options = options;
        KnownKeys = options.Select(static option => option.Key).ToArray();
        _byKey = options.ToDictionary(static option => option.Key, StringComparer.Ordinal);
    }

    public IReadOnlyList<CompanyModuleFlagOption> Options { get; }

    public IReadOnlyList<string> KnownKeys { get; }

    public ModuleManifestV1? FindManifest(string moduleKey)
    {
        if (string.IsNullOrWhiteSpace(moduleKey))
        {
            return null;
        }

        var normalized = moduleKey.Trim().ToLowerInvariant();
        return _registry.TryGet(normalized, out var manifest)
               && manifest.Activation.Mode == ModuleManifestVocabulary.ActivationCompanyFlag
            ? manifest
            : null;
    }

    public string NormalizeKey(string moduleKey)
    {
        if (string.IsNullOrWhiteSpace(moduleKey))
        {
            throw new InvalidOperationException("Module key is required.");
        }

        var normalized = moduleKey.Trim().ToLowerInvariant();
        if (!_byKey.ContainsKey(normalized))
        {
            throw new InvalidOperationException($"Unknown company module flag key '{normalized}'.");
        }

        return normalized;
    }

    public bool IsKnown(string moduleKey) =>
        !string.IsNullOrWhiteSpace(moduleKey) && _byKey.ContainsKey(moduleKey.Trim().ToLowerInvariant());
}

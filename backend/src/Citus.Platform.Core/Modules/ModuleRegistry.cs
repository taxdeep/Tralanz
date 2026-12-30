namespace Citus.Platform.Core.Modules;

/// <summary>
/// Process-wide validated view of every registered <see cref="IModuleManifest"/>.
/// Construction validates the full contract and topologically orders modules so
/// dependents come after their dependencies; any violation throws
/// <see cref="ModuleManifestValidationException"/> (fail-fast at startup).
/// </summary>
public sealed class ModuleRegistry
{
    public ModuleRegistry(
        IEnumerable<IModuleManifest> manifests,
        ModuleManifestValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(manifests);

        var declared = manifests
            .Where(static descriptor => descriptor is not null)
            .Select(static descriptor => descriptor.Manifest)
            .ToArray();

        var result = ModuleManifestValidator.Validate(declared, options ?? new ModuleManifestValidationOptions());
        if (!result.IsValid)
        {
            throw new ModuleManifestValidationException(result.Errors);
        }

        Modules = result.OrderedModules;
        ById = Modules.ToDictionary(static manifest => manifest.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<ModuleManifestV1> Modules { get; }

    public IReadOnlyDictionary<string, ModuleManifestV1> ById { get; }

    public bool IsRegistered(string? moduleId) =>
        !string.IsNullOrWhiteSpace(moduleId) && ById.ContainsKey(moduleId);

    public bool TryGet(string? moduleId, out ModuleManifestV1 manifest)
    {
        if (!string.IsNullOrWhiteSpace(moduleId) && ById.TryGetValue(moduleId, out var found))
        {
            manifest = found;
            return true;
        }

        manifest = null!;
        return false;
    }

    public ModuleManifestV1 GetRequired(string moduleId)
    {
        if (!TryGet(moduleId, out var manifest))
        {
            throw new KeyNotFoundException($"Module '{moduleId}' is not registered in the module registry.");
        }

        return manifest;
    }
}

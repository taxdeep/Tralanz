using System.Text.RegularExpressions;

namespace Citus.Platform.Core.Modules;

public sealed record class ModuleManifestError(string Code, string ModuleId, string Message);

public sealed class ModuleManifestValidationException : Exception
{
    public ModuleManifestValidationException(IReadOnlyList<ModuleManifestError> errors)
        : base(BuildMessage(errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<ModuleManifestError> Errors { get; }

    private static string BuildMessage(IReadOnlyList<ModuleManifestError> errors)
    {
        var lines = errors.Select(error => $"[{error.Code}] {error.ModuleId}: {error.Message}");
        return "Module manifest validation failed:" + Environment.NewLine + string.Join(Environment.NewLine, lines);
    }
}

public sealed class ModuleManifestValidationOptions
{
    public IReadOnlySet<string> KnownPermissions { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public IReadOnlySet<string> NavSections { get; init; } = ModuleManifestVocabulary.NavSections;
}

public sealed record class ModuleManifestValidationResult(
    IReadOnlyList<ModuleManifestV1> OrderedModules,
    IReadOnlyList<ModuleManifestError> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

public static class ModuleManifestValidator
{
    private static readonly Regex IdPattern = new(@"^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)*$", RegexOptions.CultureInvariant);
    private const int MaxIdLength = 64;
    private static readonly Regex MigrationPattern = new(@"^deploy/migrations/\d{4}-\d{2}-\d{2}-.+\.sql$", RegexOptions.CultureInvariant);

    public static ModuleManifestValidationResult Validate(
        IReadOnlyList<ModuleManifestV1>? manifests,
        ModuleManifestValidationOptions? options = null)
    {
        options ??= new ModuleManifestValidationOptions();
        var errors = new List<ModuleManifestError>();
        var list = manifests ?? Array.Empty<ModuleManifestV1>();
        var byId = new Dictionary<string, ModuleManifestV1>(StringComparer.Ordinal);
        var ordered = new List<ModuleManifestV1>(list.Count);

        foreach (var manifest in list)
        {
            if (manifest is null)
            {
                errors.Add(new ModuleManifestError("M000", "(null)", "Manifest entry is null."));
                continue;
            }

            ValidateShape(manifest, options, errors);

            var id = manifest.Id;
            if (IsValidId(id))
            {
                if (!byId.TryAdd(id, manifest))
                {
                    errors.Add(new ModuleManifestError("M002", id, $"Duplicate module id '{id}'."));
                }
            }
        }

        foreach (var manifest in byId.Values)
        {
            foreach (var dependency in manifest.DependsOn ?? Array.Empty<string>())
            {
                if (string.Equals(dependency, manifest.Id, StringComparison.Ordinal))
                {
                    errors.Add(new ModuleManifestError("M015", manifest.Id, "Module cannot depend on itself."));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(dependency) || !byId.ContainsKey(dependency))
                {
                    errors.Add(new ModuleManifestError("M024", manifest.Id, $"Dependency '{dependency}' is not registered."));
                }
            }
        }

        var topo = SortTopologically(byId, errors);
        ordered.AddRange(topo);

        return new ModuleManifestValidationResult(ordered, errors);
    }

    private static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= MaxIdLength && IdPattern.IsMatch(id);

    private static void ValidateShape(
        ModuleManifestV1 manifest,
        ModuleManifestValidationOptions options,
        List<ModuleManifestError> errors)
    {
        var id = string.IsNullOrWhiteSpace(manifest.Id) ? "(missing)" : manifest.Id;

        if (manifest.SchemaVersion != ModuleManifestV1.CurrentSchemaVersion)
        {
            errors.Add(new ModuleManifestError("M003", id, $"schemaVersion must be {ModuleManifestV1.CurrentSchemaVersion}, found {manifest.SchemaVersion}."));
        }

        if (!IsValidId(manifest.Id))
        {
            errors.Add(new ModuleManifestError("M001", id, "id must match ^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*)*$ and be at most 64 characters."));
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            errors.Add(new ModuleManifestError("M004", id, "name is required."));
        }

        if (!ModuleManifestVocabulary.Categories.Contains(manifest.Category ?? string.Empty))
        {
            errors.Add(new ModuleManifestError("M005", id, $"category '{manifest.Category}' is not one of core|engine|business|platform|ai|connector."));
        }

        if (!ModuleManifestVersion.TryParse(manifest.Version))
        {
            errors.Add(new ModuleManifestError("M006", id, $"version '{manifest.Version}' must be a three-segment semantic version."));
        }

        if (manifest.Display is null || string.IsNullOrWhiteSpace(manifest.Display.Title))
        {
            errors.Add(new ModuleManifestError("M007", id, "display.title is required."));
        }
        else if (manifest.Display.NavSection is null || !options.NavSections.Contains(manifest.Display.NavSection))
        {
            errors.Add(new ModuleManifestError("M008", id, $"display.navSection '{manifest.Display.NavSection}' is not an authoritative navigation section."));
        }

        if (manifest.Activation is null || !ModuleManifestVocabulary.ActivationModes.Contains(manifest.Activation.Mode ?? string.Empty))
        {
            errors.Add(new ModuleManifestError("M009", id, $"activation.mode '{manifest.Activation?.Mode}' must be always_on|company_flag|policy_table."));
        }
        else if (manifest.Activation.Mode == ModuleManifestVocabulary.ActivationCompanyFlag)
        {
            if (manifest.Activation.DefaultEnabled)
            {
                errors.Add(new ModuleManifestError("M010", id, "activation.defaultEnabled must be false for company_flag modules."));
            }

            if (string.IsNullOrWhiteSpace(manifest.Activation.TogglePermission))
            {
                errors.Add(new ModuleManifestError("M022", id, "activation.togglePermission is required for company_flag modules."));
            }
            else if (!options.KnownPermissions.Contains(manifest.Activation.TogglePermission))
            {
                errors.Add(new ModuleManifestError("M023", id, $"activation.togglePermission '{manifest.Activation.TogglePermission}' is not in the permission catalog."));
            }
        }

        if (manifest.Schema is null)
        {
            errors.Add(new ModuleManifestError("M011", id, "schema block is required."));
        }

        if (string.IsNullOrWhiteSpace(manifest.PostingContract))
        {
            errors.Add(new ModuleManifestError("M012", id, "postingContract is required (use 'none' for pure query/configuration modules)."));
        }
        else if (!string.Equals(manifest.PostingContract, ModuleManifestV1.PostingContractNone, StringComparison.Ordinal)
                 && !manifest.PostingContract.Contains(ModuleManifestVocabulary.PostingEngineMarker, StringComparison.Ordinal))
        {
            errors.Add(new ModuleManifestError("M013", id, "postingContract must mention Engines.Posting unless it is 'none'."));
        }

        if (!ModuleManifestVocabulary.UninstallPolicies.Contains(manifest.UninstallPolicy ?? string.Empty))
        {
            errors.Add(new ModuleManifestError("M014", id, $"uninstallPolicy '{manifest.UninstallPolicy}' must be block_if_data_exists|metadata_only."));
        }

        foreach (var permission in manifest.Permissions ?? Array.Empty<string>())
        {
            if (!options.KnownPermissions.Contains(permission))
            {
                errors.Add(new ModuleManifestError("M016", id, $"permission '{permission}' is not in the permission catalog."));
            }
        }

        foreach (var migration in manifest.Schema?.Migrations ?? Array.Empty<string>())
        {
            if (!MigrationPattern.IsMatch(migration ?? string.Empty))
            {
                errors.Add(new ModuleManifestError("M021", id, $"migration '{migration}' must match deploy/migrations/YYYY-MM-DD-*.sql."));
            }
        }

        foreach (var nav in manifest.NavContributions ?? Array.Empty<ModuleNavContribution>())
        {
            if (nav is null)
            {
                errors.Add(new ModuleManifestError("M017", id, "navContributions entry is null."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(nav.Section) || !options.NavSections.Contains(nav.Section))
            {
                errors.Add(new ModuleManifestError("M019", id, $"navContribution section '{nav.Section}' is not an authoritative navigation section."));
            }

            if (string.IsNullOrWhiteSpace(nav.Title) || string.IsNullOrWhiteSpace(nav.Href))
            {
                errors.Add(new ModuleManifestError("M020", id, "navContribution requires title and href."));
            }

            var isCompanyFlag = manifest.Activation?.Mode == ModuleManifestVocabulary.ActivationCompanyFlag;
            if (isCompanyFlag)
            {
                if (!string.Equals(nav.ModuleKey, manifest.Id, StringComparison.Ordinal))
                {
                    errors.Add(new ModuleManifestError("M017", id, "navContribution.moduleKey must equal the manifest id for company_flag modules."));
                }
            }
            else if (nav.ModuleKey is not null && !string.Equals(nav.ModuleKey, manifest.Id, StringComparison.Ordinal))
            {
                errors.Add(new ModuleManifestError("M018", id, "navContribution.moduleKey must be null or equal the manifest id."));
            }
        }
    }

    private static List<ModuleManifestV1> SortTopologically(
        IReadOnlyDictionary<string, ModuleManifestV1> byId,
        List<ModuleManifestError> errors)
    {
        var indegree = new Dictionary<string, int>(StringComparer.Ordinal);
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var id in byId.Keys)
        {
            indegree[id] = 0;
            dependents[id] = new List<string>();
        }

        foreach (var (id, manifest) in byId)
        {
            foreach (var dependency in manifest.DependsOn ?? Array.Empty<string>())
            {
                if (string.Equals(dependency, id, StringComparison.Ordinal) || !byId.ContainsKey(dependency))
                {
                    continue;
                }

                indegree[id]++;
                dependents[dependency].Add(id);
            }
        }

        var ready = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (id, count) in indegree)
        {
            if (count == 0) ready.Add(id);
        }

        var ordered = new List<ModuleManifestV1>(byId.Count);
        while (ready.Count > 0)
        {
            var current = ready.Min!;
            ready.Remove(current);
            ordered.Add(byId[current]);

            foreach (var next in dependents[current])
            {
                indegree[next]--;
                if (indegree[next] == 0) ready.Add(next);
            }
        }

        if (ordered.Count < byId.Count)
        {
            var remaining = new SortedSet<string>(byId.Keys.Where(id => indegree[id] > 0), StringComparer.Ordinal);
            var cyclePath = FindCyclePath(remaining, byId);
            errors.Add(new ModuleManifestError(
                "M025",
                cyclePath.Count > 0 ? cyclePath[0] : "(unknown)",
                $"Dependency cycle detected: {string.Join(" -> ", cyclePath)}."));
        }

        return ordered;
    }

    private static List<string> FindCyclePath(IReadOnlySet<string> remaining, IReadOnlyDictionary<string, ModuleManifestV1> byId)
    {
        var path = new List<string>();
        if (remaining.Count == 0) return path;

        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 0=unseen, 1=visiting, 2=done

        bool Visit(string id)
        {
            state[id] = 1;
            path.Add(id);
            foreach (var dependency in byId[id].DependsOn ?? Array.Empty<string>())
            {
                if (!remaining.Contains(dependency)) continue;
                var depState = state.GetValueOrDefault(dependency, 0);
                if (depState == 1)
                {
                    var start = path.IndexOf(dependency);
                    path.Add(dependency);
                    if (start > 0) path.RemoveRange(0, start);
                    return true;
                }

                if (depState == 0 && Visit(dependency)) return true;
            }

            path.RemoveAt(path.Count - 1);
            state[id] = 2;
            return false;
        }

        foreach (var id in remaining.OrderBy(x => x, StringComparer.Ordinal))
        {
            if (state.GetValueOrDefault(id, 0) == 0 && Visit(id)) return path;
        }

        return path;
    }
}

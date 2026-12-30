using System.Text.RegularExpressions;

namespace Citus.Platform.Core.Imports;

/// <summary>Values mapped to one row, handed to kind validation/commit.</summary>
public sealed record class ImportRowContext(
    string CompanyId,
    int RowNumber,
    IReadOnlyDictionary<string, string> Values,
    string? ActorUserId = null);

/// <summary>
/// A staged import kind (customers, vendors, ...). Implementations own the
/// field catalog, duplicate business key and the call into the existing
/// application services (numbering, validation, audit) — never raw table SQL.
/// </summary>
public interface IImportKind
{
    string Kind { get; }

    string DisplayName { get; }

    /// <summary>Human label used in duplicate / error messages ("Customer", "Vendor").</summary>
    string EntityLabel { get; }

    IReadOnlyList<ImportField> Fields { get; }

    /// <summary>Field keys whose combined value identifies an existing record.</summary>
    IReadOnlyList<string> BusinessKeyFields { get; }

    /// <summary>
    /// Returns canonical business keys (<see cref="ImportFieldRules.CanonicalText"/>)
    /// for records that already exist in the company.
    /// </summary>
    Task<IReadOnlyCollection<string>> ListExistingBusinessKeysAsync(
        string companyId,
        CancellationToken cancellationToken);

    Task<ImportRowValidation> ValidateAsync(
        ImportRowContext context,
        CancellationToken cancellationToken);

    Task<ImportRowOutcome> CommitAsync(
        ImportRowContext context,
        CancellationToken cancellationToken);
}

/// <summary>
/// DI-resolved registry of import kinds. Fails fast on blank/duplicate keys,
/// empty field lists, duplicate field keys or business keys that are not part
/// of the field catalog.
/// </summary>
public sealed class ImportKindCatalog
{
    public const string KindPattern = "^[a-z][a-z0-9_.-]{0,49}$";

    private readonly Dictionary<string, IImportKind> _kinds;

    public ImportKindCatalog(IEnumerable<IImportKind> kinds)
    {
        ArgumentNullException.ThrowIfNull(kinds);

        _kinds = new Dictionary<string, IImportKind>(StringComparer.Ordinal);
        foreach (var kind in kinds)
        {
            if (kind is null)
            {
                continue;
            }

            var key = kind.Kind?.Trim().ToLowerInvariant() ?? string.Empty;
            if (key.Length == 0 || !Regex.IsMatch(key, KindPattern))
            {
                throw new InvalidOperationException(
                    $"Import kind '{kind.GetType().Name}' declares invalid kind '{kind.Kind}'.");
            }

            if (kind.Fields.Count == 0)
            {
                throw new InvalidOperationException($"Import kind '{key}' must declare at least one field.");
            }

            var fieldKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in kind.Fields)
            {
                if (string.IsNullOrWhiteSpace(field.Key) || !fieldKeys.Add(field.Key))
                {
                    throw new InvalidOperationException(
                        $"Import kind '{key}' has a blank or duplicate field key '{field.Key}'.");
                }
            }

            if (kind.BusinessKeyFields.Count == 0 ||
                kind.BusinessKeyFields.Any(field => !fieldKeys.Contains(field)))
            {
                throw new InvalidOperationException(
                    $"Import kind '{key}' declares business key fields that are not part of its field catalog.");
            }

            if (!_kinds.TryAdd(key, kind))
            {
                throw new InvalidOperationException($"Duplicate import kind registration for '{key}'.");
            }
        }
    }

    public IReadOnlyList<IImportKind> All =>
        _kinds.Values.OrderBy(kind => kind.Kind, StringComparer.Ordinal).ToArray();

    public bool TryGet(string? kind, out IImportKind found)
    {
        var key = kind?.Trim().ToLowerInvariant() ?? string.Empty;
        return _kinds.TryGetValue(key, out found!);
    }
}

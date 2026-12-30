using System.Text.Json;

namespace Citus.Platform.Core.Imports;

/// <summary>Result of validating a submitted column-to-field mapping.</summary>
public sealed record class ImportMappingResult(
    IReadOnlyDictionary<string, string> Mapping,
    IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>Helpers to read the JSON shapes stored on import batches and rows.</summary>
public static class ImportBatchJson
{
    public static IReadOnlyList<string> ReadColumns(JsonElement summary)
    {
        if (summary.ValueKind == JsonValueKind.Object &&
            summary.TryGetProperty("columns", out var columns) &&
            columns.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in columns.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var text = item.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        list.Add(text);
                    }
                }
            }

            return list;
        }

        return Array.Empty<string>();
    }

    public static IReadOnlyDictionary<string, string> ReadStringMap(JsonElement element)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return map;
        }

        foreach (var property in element.EnumerateObject())
        {
            map[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                _ => property.Value.GetRawText(),
            };
        }

        return map;
    }

    public static IReadOnlyList<string> ReadErrors(JsonElement errors)
    {
        if (errors.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>();
        foreach (var item in errors.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    list.Add(text);
                }
            }
        }

        return list;
    }
}

/// <summary>
/// Pure row evaluator shared by synchronous validation and the
/// <c>import.validate</c> handler: maps raw rows through the column mapping,
/// runs kind-level validation, then enforces batch-wide and existing-record
/// business-key uniqueness.
/// </summary>
public static class ImportRowEvaluator
{
    public static Dictionary<string, string> MapValues(
        ImportRowRecord row,
        IReadOnlyDictionary<string, string> mapping,
        IImportKind kind)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in kind.Fields)
        {
            values[field.Key] = string.Empty;
        }

        foreach (var (column, fieldKey) in mapping)
        {
            if (!values.ContainsKey(fieldKey))
            {
                continue;
            }

            values[fieldKey] = row.Raw.TryGetValue(column, out var raw) ? raw ?? string.Empty : string.Empty;
        }

        return values;
    }

    public static async Task<IReadOnlyList<ImportRowValidationEntry>> EvaluateAsync(
        string companyId,
        IReadOnlyList<ImportRowRecord> rows,
        IImportKind kind,
        IReadOnlyDictionary<string, string> mapping,
        IReadOnlyCollection<string> existingBusinessKeys,
        CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(existingBusinessKeys, StringComparer.Ordinal);
        var firstSeen = new Dictionary<string, int>(StringComparer.Ordinal);
        var fieldLabels = kind.Fields.ToDictionary(field => field.Key, field => field.Label, StringComparer.Ordinal);
        var entries = new List<ImportRowValidationEntry>(rows.Count);

        foreach (var row in rows.OrderBy(item => item.RowNumber))
        {
            var values = MapValues(row, mapping, kind);
            var validation = await kind.ValidateAsync(
                new ImportRowContext(companyId, row.RowNumber, values),
                cancellationToken);

            var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in validation.Normalized)
            {
                normalized[key] = value ?? string.Empty;
            }

            foreach (var field in kind.Fields)
            {
                if (!normalized.ContainsKey(field.Key))
                {
                    normalized[field.Key] = string.Empty;
                }
            }

            var errors = new List<string>(validation.Errors);
            var businessKey = ImportFieldRules.BuildBusinessKey(kind.BusinessKeyFields, normalized);
            if (businessKey is not null)
            {
                var (keyLabel, keyValue) = DescribeBusinessKey(kind, fieldLabels, normalized);
                if (existing.Contains(businessKey))
                {
                    errors.Add(
                        $"A {kind.EntityLabel.ToLowerInvariant()} with {keyLabel} '{keyValue}' already exists.");
                }
                else if (firstSeen.TryGetValue(businessKey, out var firstRow))
                {
                    errors.Add(
                        $"Duplicate {keyLabel} '{keyValue}' in this batch (first seen at row {firstRow}).");
                }
                else
                {
                    firstSeen[businessKey] = row.RowNumber;
                }
            }

            entries.Add(new ImportRowValidationEntry(
                row.RowNumber,
                normalized,
                errors.Count == 0 ? ImportRowStatuses.Valid : ImportRowStatuses.Invalid,
                errors));
        }

        return entries;
    }

    private static (string Label, string Value) DescribeBusinessKey(
        IImportKind kind,
        IReadOnlyDictionary<string, string> fieldLabels,
        IReadOnlyDictionary<string, string> normalized)
    {
        var labels = kind.BusinessKeyFields.Select(field =>
            fieldLabels.TryGetValue(field, out var label) ? label : field);
        var values = kind.BusinessKeyFields.Select(field =>
            normalized.TryGetValue(field, out var value) ? value : string.Empty);
        return (string.Join(" / ", labels), string.Join(" / ", values));
    }
}

/// <summary>
/// Business rules of staged imports (P2.5): mapping validation, batch
/// validation orchestration and downloadable error CSV construction.
/// </summary>
public sealed class ImportWorkflow
{
    private readonly IImportStore _store;
    private readonly ImportKindCatalog _catalog;

    public ImportWorkflow(IImportStore store, ImportKindCatalog catalog)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public ImportKindCatalog Catalog => _catalog;

    public ImportMappingResult ValidateMapping(
        IImportKind kind,
        IReadOnlyList<string> columns,
        IReadOnlyDictionary<string, string>? submitted)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(columns);

        if (submitted is null || submitted.Count == 0)
        {
            return new ImportMappingResult(
                new Dictionary<string, string>(StringComparer.Ordinal),
                new[] { "Map at least one CSV column to an import field." });
        }

        if (submitted.Count > ImportLimits.MaxMappingEntries)
        {
            return new ImportMappingResult(
                new Dictionary<string, string>(StringComparer.Ordinal),
                new[] { $"A mapping may contain at most {ImportLimits.MaxMappingEntries} entries." });
        }

        var errors = new List<string>();
        var columnSet = new HashSet<string>(columns, StringComparer.Ordinal);
        var fields = kind.Fields.ToDictionary(field => field.Key, StringComparer.Ordinal);
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        var fieldOwners = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (rawColumn, rawFieldKey) in submitted)
        {
            var column = rawColumn?.Trim() ?? string.Empty;
            var fieldKey = rawFieldKey?.Trim() ?? string.Empty;
            if (fieldKey.Length == 0)
            {
                continue;
            }

            if (column.Length == 0)
            {
                errors.Add("CSV column name is required.");
                continue;
            }

            if (!columnSet.Contains(column))
            {
                errors.Add($"CSV column '{column}' does not exist in the uploaded file.");
                continue;
            }

            if (!fields.ContainsKey(fieldKey))
            {
                errors.Add($"Unknown field '{fieldKey}' for import kind '{kind.Kind}'.");
                continue;
            }

            if (fieldOwners.TryGetValue(fieldKey, out var owner))
            {
                errors.Add(
                    $"Field '{fields[fieldKey].Label}' is mapped from more than one column ('{owner}' and '{column}').");
                continue;
            }

            fieldOwners[fieldKey] = column;
            normalized[column] = fieldKey;
        }

        foreach (var field in kind.Fields.Where(field => field.Required))
        {
            if (!fieldOwners.ContainsKey(field.Key))
            {
                errors.Add($"Required field '{field.Label}' is not mapped.");
            }
        }

        if (errors.Count == 0 && normalized.Count == 0)
        {
            errors.Add("Map at least one CSV column to an import field.");
        }

        return new ImportMappingResult(normalized, errors);
    }

    /// <summary>
    /// Validates every row of the batch against the stored mapping and persists
    /// the normalized rows + counts, moving the batch to <c>validated</c>.
    /// Invalid rows do not block other rows.
    /// </summary>
    public async Task<ImportBatchOutcome> ValidateBatchAsync(
        ImportBatchRecord batch,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (!_catalog.TryGet(batch.Kind, out var kind))
        {
            return new ImportBatchOutcome(
                ImportWriteStatus.InvalidRequest,
                batch,
                $"Unknown import kind '{batch.Kind}'.");
        }

        if (!ImportBatchStatuses.CanValidate(batch.Status))
        {
            return new ImportBatchOutcome(
                ImportWriteStatus.InvalidState,
                batch,
                $"Import batch in status '{batch.Status}' cannot be validated.");
        }

        var columns = ImportBatchJson.ReadColumns(batch.Summary);
        var mapping = ImportBatchJson.ReadStringMap(batch.Mapping);
        var mappingResult = ValidateMapping(kind, columns, mapping);
        if (!mappingResult.IsValid)
        {
            return new ImportBatchOutcome(
                ImportWriteStatus.InvalidRequest,
                batch,
                "The column mapping is invalid.",
                mappingResult.Errors);
        }

        var rows = await _store.ListRowsAsync(batch.CompanyId, batch.Id, cancellationToken);
        var existingKeys = await kind.ListExistingBusinessKeysAsync(batch.CompanyId, cancellationToken);
        var entries = await ImportRowEvaluator.EvaluateAsync(
            batch.CompanyId,
            rows,
            kind,
            mappingResult.Mapping,
            existingKeys,
            cancellationToken);

        var updated = await _store.ApplyValidationAsync(
            batch.CompanyId,
            batch.Id,
            actorUserId,
            mappingResult.Mapping,
            entries,
            cancellationToken);

        return updated is null
            ? new ImportBatchOutcome(
                ImportWriteStatus.InvalidState,
                batch,
                "The import batch changed while validation was running.")
            : new ImportBatchOutcome(ImportWriteStatus.Ok, updated);
    }

    public static string BuildErrorCsv(ImportBatchRecord batch, IReadOnlyList<ImportRowRecord> rows)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(rows);
        return ImportCsvErrorFile.Build(ImportBatchJson.ReadColumns(batch.Summary), rows);
    }
}

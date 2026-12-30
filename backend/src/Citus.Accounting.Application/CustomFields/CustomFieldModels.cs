using System.Text.Json;

namespace Citus.Accounting.Application.CustomFields;

public sealed record CustomFieldOption(string Value, string Label);

/// <summary>
/// Type-specific validation rules stored in <c>custom_field_definitions.validation</c>.
/// Numeric bounds are kept as invariant text so decimal precision never passes
/// through a binary floating point representation.
/// </summary>
public sealed record CustomFieldValidationRules
{
    public int? MaxLength { get; init; }

    public string? Pattern { get; init; }

    public string? Min { get; init; }

    public string? Max { get; init; }

    public int? Precision { get; init; }

    public int? Scale { get; init; }

    public bool Required { get; init; }

    public string? DefaultValue { get; init; }
}

/// <summary>
/// Validated + normalized definition payload handed to the store.
/// </summary>
public sealed record CustomFieldDefinitionDraft(
    string EntityName,
    string FieldKey,
    string Label,
    string FieldType,
    IReadOnlyList<CustomFieldOption> Options,
    CustomFieldValidationRules Validation,
    string? ReadPermission,
    string? WritePermission,
    int DisplayOrder,
    bool IsActive);

public sealed record CustomFieldDefinitionRecord(
    Guid Id,
    string CompanyId,
    string EntityName,
    string FieldKey,
    string Label,
    string FieldType,
    IReadOnlyList<CustomFieldOption> Options,
    CustomFieldValidationRules Validation,
    string? ReadPermission,
    string? WritePermission,
    int DisplayOrder,
    bool IsActive,
    DateTimeOffset CreatedAt,
    string? CreatedByUserId,
    DateTimeOffset UpdatedAt,
    string? UpdatedByUserId);

public sealed record CustomFieldValidationIssue(string Code, string? FieldKey, string Message);

public sealed record CustomFieldDefinitionValidation(
    CustomFieldDefinitionDraft? Normalized,
    IReadOnlyList<CustomFieldValidationIssue> Issues)
{
    public bool IsValid => Issues.Count == 0 && Normalized is not null;
}

/// <summary>
/// Stored value set for one entity. <see cref="Values"/> is detached (cloned)
/// JSON so it is safe to keep after the reader is disposed.
/// </summary>
public sealed record CustomFieldValueSnapshot(
    IReadOnlyDictionary<string, JsonElement> Values,
    DateTimeOffset? UpdatedAt,
    string? UpdatedByUserId);

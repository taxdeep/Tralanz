using System.Text.Json;

namespace Citus.Ui.Shared.Business;

/// <summary>
/// P2.1 wire contracts for custom fields. Shared between the Business API
/// (serialized responses) and the Blazor client / panel (deserialized).
/// </summary>
public static class CustomFieldTypes
{
    public const string Text = "text";
    public const string Textarea = "textarea";
    public const string Number = "number";
    public const string Decimal = "decimal";
    public const string Date = "date";
    public const string Boolean = "boolean";
    public const string Select = "select";

    public static IReadOnlyList<string> All { get; } = [Text, Textarea, Number, Decimal, Date, Boolean, Select];

    public static string DisplayLabel(string fieldType) => fieldType switch
    {
        Text => "Text",
        Textarea => "Multi-line text",
        Number => "Whole number",
        Decimal => "Decimal",
        Date => "Date",
        Boolean => "Yes / No",
        Select => "Select",
        _ => fieldType,
    };
}

/// <summary>
/// Client-side copy of the custom-field entity whitelist. The server remains
/// authoritative; this only drives pickers and labels in the settings UI.
/// </summary>
public static class CustomFieldEntities
{
    public const string Customers = "customers";
    public const string Vendors = "vendors";

    public static IReadOnlyList<string> Extendable { get; } = [Customers, Vendors];

    public static string DisplayLabel(string entityName) => entityName switch
    {
        Customers => "Customers",
        Vendors => "Vendors",
        _ => entityName,
    };
}

public sealed record CustomFieldOption(string Value, string Label);

public sealed record CustomFieldValidation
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

public sealed record CustomFieldDefinitionSummary
{
    public Guid Id { get; init; }

    public string EntityName { get; init; } = string.Empty;

    public string FieldKey { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public string FieldType { get; init; } = CustomFieldTypes.Text;

    public IReadOnlyList<CustomFieldOption> Options { get; init; } = Array.Empty<CustomFieldOption>();

    public CustomFieldValidation Validation { get; init; } = new();

    public string? ReadPermission { get; init; }

    public string? WritePermission { get; init; }

    public int DisplayOrder { get; init; }

    public bool IsActive { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public string? CreatedByUserId { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string? UpdatedByUserId { get; init; }
}

/// <summary>
/// One custom field as returned to a specific caller. Fields the caller may
/// not read are omitted from the response entirely; <see cref="CanWrite"/> is
/// false when the field is read-only for this caller.
/// </summary>
public sealed record CustomFieldFieldSummary
{
    public string FieldKey { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public string FieldType { get; init; } = CustomFieldTypes.Text;

    public IReadOnlyList<CustomFieldOption> Options { get; init; } = Array.Empty<CustomFieldOption>();

    public CustomFieldValidation Validation { get; init; } = new();

    public bool CanWrite { get; init; }

    public JsonElement? Value { get; init; }
}

public sealed record CustomFieldValueSetSummary
{
    public string EntityName { get; init; } = string.Empty;

    public Guid EntityId { get; init; }

    public IReadOnlyList<CustomFieldFieldSummary> Fields { get; init; } = Array.Empty<CustomFieldFieldSummary>();
}

public sealed record CustomFieldFieldError(string FieldKey, string Message);

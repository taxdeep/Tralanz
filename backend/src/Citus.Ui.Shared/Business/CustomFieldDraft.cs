using System.Globalization;
using System.Text.Json;

namespace Citus.Ui.Shared.Business;

/// <summary>
/// Pure mapping between the server's typed JSON custom-field values and the
/// string draft the panel edits. Client-side numbers are only shaped into the
/// wire type here — the server still validates every value.
/// </summary>
public static class CustomFieldDraft
{
    public static Dictionary<string, string?> CreateEmpty(
        IEnumerable<CustomFieldFieldSummary> fields,
        bool useDefaults)
    {
        var draft = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var current = ValueToText(field.Value);
            if (string.IsNullOrEmpty(current) &&
                useDefaults &&
                !string.IsNullOrWhiteSpace(field.Validation.DefaultValue))
            {
                current = field.Validation.DefaultValue!;
            }

            draft[field.FieldKey] = current;
        }

        return draft;
    }

    public static string ValueToText(JsonElement? value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        var element = value.Value;
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(),
            _ => element.GetRawText(),
        };
    }

    /// <summary>
    /// Shapes the (writable) draft into the typed JSON value object submitted
    /// to PUT /custom-field-values. Empty inputs are omitted (full-replacement
    /// semantics clear them) and read-only fields are never sent.
    /// </summary>
    public static Dictionary<string, JsonElement> ToJsonValues(
        IReadOnlyList<CustomFieldFieldSummary> fields,
        IReadOnlyDictionary<string, string?>? draft)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (draft is null)
        {
            return result;
        }

        foreach (var field in fields)
        {
            if (!field.CanWrite || !draft.TryGetValue(field.FieldKey, out var raw))
            {
                continue;
            }

            var text = raw?.Trim() ?? string.Empty;
            if (string.Equals(field.FieldType, CustomFieldTypes.Boolean, StringComparison.Ordinal))
            {
                if (bool.TryParse(text, out var flag))
                {
                    result[field.FieldKey] = JsonSerializer.SerializeToElement(flag);
                }

                continue;
            }

            if (text.Length == 0)
            {
                continue;
            }

            if (string.Equals(field.FieldType, CustomFieldTypes.Number, StringComparison.Ordinal))
            {
                if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                {
                    result[field.FieldKey] = JsonSerializer.SerializeToElement(integer);
                }
                else
                {
                    // Leave the malformed text as a string so the server rejects
                    // it with a field-level error instead of silently dropping it.
                    result[field.FieldKey] = JsonSerializer.SerializeToElement(text);
                }

                continue;
            }

            result[field.FieldKey] = JsonSerializer.SerializeToElement(text);
        }

        return result;
    }
}

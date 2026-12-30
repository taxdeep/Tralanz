using System.Globalization;
using System.Text.RegularExpressions;

namespace Citus.Accounting.Application.CustomFields;

/// <summary>
/// P2.1 definition validation + normalization. Runs before any store call;
/// issue codes are stable identifiers the API returns to the UI as field-level
/// errors, so the same rules are testable without a database.
/// </summary>
public static class CustomFieldDefinitionValidator
{
    private static readonly Regex FieldKeyPattern = new(@"^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant);
    private const NumberStyles DecimalStyles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    public static CustomFieldDefinitionValidation ValidateAndNormalize(
        CustomFieldDefinitionDraft? draft,
        IReadOnlySet<string> knownPermissions)
    {
        var issues = new List<CustomFieldValidationIssue>();
        if (draft is null)
        {
            issues.Add(new("CF_DRAFT_REQUIRED", null, "Custom field definition payload is required."));
            return new CustomFieldDefinitionValidation(null, issues);
        }

        var entityName = (draft.EntityName ?? string.Empty).Trim();
        var entityValid = true;
        if (CustomFieldEntityCatalog.IsForbidden(entityName))
        {
            issues.Add(new(
                "CF_ENTITY_FORBIDDEN",
                null,
                $"Entity '{entityName}' is protected accounting or identity data and cannot be extended with custom fields."));
            entityValid = false;
        }
        else if (!CustomFieldEntityCatalog.IsExtendable(entityName))
        {
            issues.Add(new(
                "CF_ENTITY_UNKNOWN",
                null,
                $"Entity '{entityName}' is not in the custom-field whitelist ({string.Join(", ", CustomFieldEntityCatalog.ExtendableEntities)})."));
            entityValid = false;
        }

        var fieldKey = (draft.FieldKey ?? string.Empty).Trim();
        if (!FieldKeyPattern.IsMatch(fieldKey))
        {
            issues.Add(new(
                "CF_KEY_INVALID",
                fieldKey,
                "Field key must start with a lowercase letter and use only lowercase letters, digits, or underscores (max 40 characters)."));
        }
        else if (entityValid && CustomFieldEntityCatalog.ReservedFieldKeys(entityName).Contains(fieldKey))
        {
            issues.Add(new(
                "CF_KEY_RESERVED",
                fieldKey,
                $"Field key '{fieldKey}' conflicts with a core column of '{entityName}'."));
        }

        var label = (draft.Label ?? string.Empty).Trim();
        if (label.Length == 0)
        {
            issues.Add(new("CF_LABEL_REQUIRED", fieldKey, "Label is required."));
        }
        else if (label.Length > CustomFieldBounds.LabelMaxLength)
        {
            issues.Add(new(
                "CF_LABEL_TOO_LONG",
                fieldKey,
                $"Label must be at most {CustomFieldBounds.LabelMaxLength} characters."));
        }

        var fieldType = (draft.FieldType ?? string.Empty).Trim().ToLowerInvariant();
        var typeKnown = CustomFieldTypeNames.IsKnown(fieldType);
        if (!typeKnown)
        {
            issues.Add(new(
                "CF_TYPE_INVALID",
                fieldKey,
                $"Field type must be one of: {string.Join(", ", CustomFieldTypeNames.All)}."));
        }

        var options = NormalizeOptions(draft.Options, fieldType, typeKnown, fieldKey, issues);
        var rules = NormalizeRules(draft.Validation, fieldType, typeKnown, options, fieldKey, issues);

        var readPermission = NormalizePermission(draft.ReadPermission, knownPermissions, "read_permission", fieldKey, issues);
        var writePermission = NormalizePermission(draft.WritePermission, knownPermissions, "write_permission", fieldKey, issues);

        if (issues.Count > 0)
        {
            return new CustomFieldDefinitionValidation(null, issues);
        }

        var normalized = new CustomFieldDefinitionDraft(
            entityName,
            fieldKey,
            label,
            fieldType,
            options,
            rules,
            readPermission,
            writePermission,
            draft.DisplayOrder,
            draft.IsActive);
        return new CustomFieldDefinitionValidation(normalized, issues);
    }

    private static IReadOnlyList<CustomFieldOption> NormalizeOptions(
        IReadOnlyList<CustomFieldOption>? raw,
        string fieldType,
        bool typeKnown,
        string fieldKey,
        List<CustomFieldValidationIssue> issues)
    {
        var incoming = raw ?? Array.Empty<CustomFieldOption>();
        if (!typeKnown)
        {
            return Array.Empty<CustomFieldOption>();
        }

        if (!string.Equals(fieldType, CustomFieldTypeNames.Select, StringComparison.Ordinal))
        {
            if (incoming.Count > 0)
            {
                issues.Add(new("CF_OPTIONS_NOT_APPLICABLE", fieldKey, "Options are only allowed for select fields."));
            }

            return Array.Empty<CustomFieldOption>();
        }

        if (incoming.Count == 0)
        {
            issues.Add(new("CF_OPTIONS_REQUIRED", fieldKey, "A select field needs at least one option."));
            return Array.Empty<CustomFieldOption>();
        }

        if (incoming.Count > CustomFieldBounds.MaxSelectOptions)
        {
            issues.Add(new(
                "CF_OPTIONS_TOO_MANY",
                fieldKey,
                $"A select field can have at most {CustomFieldBounds.MaxSelectOptions} options."));
            return Array.Empty<CustomFieldOption>();
        }

        var normalized = new List<CustomFieldOption>(incoming.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in incoming)
        {
            var value = (option?.Value ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                issues.Add(new("CF_OPTIONS_VALUE_BLANK", fieldKey, "Select option values cannot be blank."));
                continue;
            }

            if (!seen.Add(value))
            {
                issues.Add(new("CF_OPTIONS_DUPLICATE", fieldKey, $"Duplicate select option value '{value}'."));
                continue;
            }

            var label = (option?.Label ?? string.Empty).Trim();
            normalized.Add(new CustomFieldOption(value, label.Length == 0 ? value : label));
        }

        return normalized;
    }

    private static CustomFieldValidationRules NormalizeRules(
        CustomFieldValidationRules? raw,
        string fieldType,
        bool typeKnown,
        IReadOnlyList<CustomFieldOption> options,
        string fieldKey,
        List<CustomFieldValidationIssue> issues)
    {
        var incoming = raw ?? new CustomFieldValidationRules();
        var maxLength = incoming.MaxLength;
        var pattern = NormalizeText(incoming.Pattern);
        var min = NormalizeText(incoming.Min);
        var max = NormalizeText(incoming.Max);
        var precision = incoming.Precision;
        var scale = incoming.Scale;
        var defaultValue = NormalizeText(incoming.DefaultValue);

        if (!typeKnown)
        {
            // Type error already reported; return the raw shape unchanged so the
            // caller gets a single root cause instead of a cascade.
            return incoming with
            {
                Pattern = pattern,
                Min = min,
                Max = max,
                DefaultValue = defaultValue,
            };
        }

        var allowsLength = fieldType is CustomFieldTypeNames.Text or CustomFieldTypeNames.Textarea;
        if (allowsLength)
        {
            maxLength ??= fieldType == CustomFieldTypeNames.Text
                ? CustomFieldBounds.TextDefaultMaxLength
                : CustomFieldBounds.TextareaDefaultMaxLength;
            if (maxLength < 1 || maxLength > CustomFieldBounds.MaxLengthUpperBound)
            {
                issues.Add(new(
                    "CF_VALIDATION_MAXLENGTH_RANGE",
                    fieldKey,
                    $"maxLength must be between 1 and {CustomFieldBounds.MaxLengthUpperBound}."));
            }
        }
        else if (maxLength is not null)
        {
            issues.Add(new("CF_VALIDATION_NOT_APPLICABLE", fieldKey, "maxLength is only allowed for text and textarea fields."));
            maxLength = null;
        }

        if (pattern is not null)
        {
            if (!string.Equals(fieldType, CustomFieldTypeNames.Text, StringComparison.Ordinal))
            {
                issues.Add(new("CF_VALIDATION_NOT_APPLICABLE", fieldKey, "pattern is only allowed for text fields."));
                pattern = null;
            }
            else if (pattern.Length > CustomFieldBounds.PatternMaxLength)
            {
                issues.Add(new(
                    "CF_VALIDATION_PATTERN_TOO_LONG",
                    fieldKey,
                    $"pattern must be at most {CustomFieldBounds.PatternMaxLength} characters."));
                pattern = null;
            }
            else
            {
                try
                {
                    _ = new Regex(pattern, RegexOptions.CultureInvariant);
                }
                catch (ArgumentException)
                {
                    issues.Add(new("CF_VALIDATION_PATTERN_INVALID", fieldKey, "pattern is not a valid regular expression."));
                    pattern = null;
                }
            }
        }

        var numericType = fieldType is CustomFieldTypeNames.Number or CustomFieldTypeNames.Decimal;
        if (!numericType && (min is not null || max is not null))
        {
            issues.Add(new("CF_VALIDATION_NOT_APPLICABLE", fieldKey, "min/max are only allowed for number and decimal fields."));
            min = null;
            max = null;
        }
        else if (numericType)
        {
            if (fieldType == CustomFieldTypeNames.Number)
            {
                if (min is not null)
                {
                    if (long.TryParse(min, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedMin))
                    {
                        min = parsedMin.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        issues.Add(new("CF_VALIDATION_MINMAX_INVALID", fieldKey, "min must be an integer for a number field."));
                        min = null;
                    }
                }

                if (max is not null)
                {
                    if (long.TryParse(max, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedMax))
                    {
                        max = parsedMax.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        issues.Add(new("CF_VALIDATION_MINMAX_INVALID", fieldKey, "max must be an integer for a number field."));
                        max = null;
                    }
                }

                if (min is not null && max is not null && long.Parse(min, CultureInfo.InvariantCulture) > long.Parse(max, CultureInfo.InvariantCulture))
                {
                    issues.Add(new("CF_VALIDATION_MINMAX_RANGE", fieldKey, "min cannot be greater than max."));
                }
            }
            else
            {
                if (min is not null)
                {
                    if (decimal.TryParse(min, DecimalStyles, CultureInfo.InvariantCulture, out var parsedMin))
                    {
                        min = parsedMin.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        issues.Add(new("CF_VALIDATION_MINMAX_INVALID", fieldKey, "min must be a decimal number for a decimal field."));
                        min = null;
                    }
                }

                if (max is not null)
                {
                    if (decimal.TryParse(max, DecimalStyles, CultureInfo.InvariantCulture, out var parsedMax))
                    {
                        max = parsedMax.ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        issues.Add(new("CF_VALIDATION_MINMAX_INVALID", fieldKey, "max must be a decimal number for a decimal field."));
                        max = null;
                    }
                }

                if (min is not null && max is not null && decimal.Parse(min, CultureInfo.InvariantCulture) > decimal.Parse(max, CultureInfo.InvariantCulture))
                {
                    issues.Add(new("CF_VALIDATION_MINMAX_RANGE", fieldKey, "min cannot be greater than max."));
                }
            }
        }

        if (fieldType == CustomFieldTypeNames.Decimal)
        {
            precision ??= CustomFieldBounds.DecimalDefaultPrecision;
            scale ??= CustomFieldBounds.DecimalDefaultScale;
            var precisionOk = precision is >= 1 and <= CustomFieldBounds.DecimalMaxPrecision;
            if (!precisionOk)
            {
                issues.Add(new(
                    "CF_VALIDATION_PRECISION_RANGE",
                    fieldKey,
                    $"precision must be between 1 and {CustomFieldBounds.DecimalMaxPrecision}."));
            }

            var scaleOk = scale is >= 0 and <= CustomFieldBounds.DecimalMaxScale;
            if (!scaleOk)
            {
                issues.Add(new(
                    "CF_VALIDATION_SCALE_RANGE",
                    fieldKey,
                    $"scale must be between 0 and {CustomFieldBounds.DecimalMaxScale}."));
            }

            if (precisionOk && scaleOk && scale > precision)
            {
                issues.Add(new("CF_VALIDATION_SCALE_EXCEEDS_PRECISION", fieldKey, "scale cannot be greater than precision."));
            }
        }
        else
        {
            if (precision is not null || scale is not null)
            {
                issues.Add(new("CF_VALIDATION_NOT_APPLICABLE", fieldKey, "precision/scale are only allowed for decimal fields."));
            }

            precision = null;
            scale = null;
        }

        var rules = new CustomFieldValidationRules
        {
            MaxLength = maxLength,
            Pattern = pattern,
            Min = min,
            Max = max,
            Precision = precision,
            Scale = scale,
            Required = incoming.Required,
            DefaultValue = defaultValue,
        };

        if (defaultValue is not null &&
            !CustomFieldValueValidator.TryNormalizeDefaultValue(fieldType, options, rules, defaultValue, out _, out var defaultError))
        {
            issues.Add(new(
                "CF_DEFAULT_VALUE_INVALID",
                fieldKey,
                $"defaultValue is invalid: {defaultError}"));
        }

        return rules;
    }

    private static string? NormalizePermission(
        string? raw,
        IReadOnlySet<string> knownPermissions,
        string fieldName,
        string fieldKey,
        List<CustomFieldValidationIssue> issues)
    {
        var trimmed = NormalizeText(raw);
        if (trimmed is null)
        {
            return null;
        }

        var token = trimmed.ToLowerInvariant();
        if (!knownPermissions.Contains(token))
        {
            issues.Add(new("CF_PERMISSION_UNKNOWN", fieldKey, $"{fieldName} '{trimmed}' is not a known permission token."));
            return null;
        }

        return token;
    }

    private static string? NormalizeText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim();
    }
}

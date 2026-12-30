using Citus.Accounting.Application.CustomFields;

namespace Citus.Accounting.Application.Tests;

/// <summary>
/// P2.1 definition rules: whitelist / forbidden entities, reserved keys, type
/// whitelist, options, validation-rule applicability, permissions and defaults.
/// All pure — no store or database involved.
/// </summary>
public sealed class CustomFieldDefinitionValidatorTests
{
    private static readonly IReadOnlySet<string> KnownPermissions = new HashSet<string>(StringComparer.Ordinal)
    {
        "ar.customer.view",
        "ar.customer.edit",
        "ap.vendor.view",
        "settings.custom_fields.view",
    };

    [Fact]
    public void Validate_NormalizesValidTextDefinitionWithDefaultMaxLength()
    {
        var draft = Draft(key: "  loyalty_tier  ", label: "  Loyalty tier  ", readPermission: "AR.CUSTOMER.VIEW  ");

        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(draft, KnownPermissions);

        Assert.True(result.IsValid);
        var normalized = result.Normalized!;
        Assert.Equal("customers", normalized.EntityName);
        Assert.Equal("loyalty_tier", normalized.FieldKey);
        Assert.Equal("Loyalty tier", normalized.Label);
        Assert.Equal("text", normalized.FieldType);
        Assert.Equal(CustomFieldBounds.TextDefaultMaxLength, normalized.Validation.MaxLength);
        Assert.Equal("ar.customer.view", normalized.ReadPermission);
        Assert.Null(normalized.WritePermission);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void Validate_TextareaDefaultsToTextareaMaxLength()
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "textarea", key: "delivery_notes"),
            KnownPermissions);

        Assert.True(result.IsValid);
        Assert.Equal(CustomFieldBounds.TextareaDefaultMaxLength, result.Normalized!.Validation.MaxLength);
    }

    [Fact]
    public void Validate_DecimalDefaultsPrecisionAndScale()
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "decimal", key: "credit_limit"),
            KnownPermissions);

        Assert.True(result.IsValid);
        Assert.Equal(CustomFieldBounds.DecimalDefaultPrecision, result.Normalized!.Validation.Precision);
        Assert.Equal(CustomFieldBounds.DecimalDefaultScale, result.Normalized.Validation.Scale);
    }

    [Theory]
    [InlineData("journal_entries")]
    [InlineData("accounts")]
    [InlineData("users")]
    [InlineData("ar_open_items")]
    public void Validate_RejectsPermanentlyForbiddenEntities(string entity)
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(entity: entity),
            KnownPermissions);

        Assert.False(result.IsValid);
        Assert.Null(result.Normalized);
        Assert.Contains(result.Issues, issue => issue.Code == "CF_ENTITY_FORBIDDEN");
    }

    [Theory]
    [InlineData("invoices")]
    [InlineData("items")]
    [InlineData("")]
    public void Validate_RejectsEntitiesOutsideWhitelist(string entity)
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(entity: entity),
            KnownPermissions);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == "CF_ENTITY_UNKNOWN");
    }

    [Theory]
    [InlineData("display_name")]
    [InlineData("id")]
    [InlineData("customer_number")]
    [InlineData("email")]
    [InlineData("payment_term_id")]
    public void Validate_RejectsKeysReservedByEntityMetadataOrColumns(string key)
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(key: key),
            KnownPermissions);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == "CF_KEY_RESERVED");
    }

    [Fact]
    public void ReservedFieldKeys_AreEntitySpecific()
    {
        var customerKeys = CustomFieldEntityCatalog.ReservedFieldKeys("customers");
        var vendorKeys = CustomFieldEntityCatalog.ReservedFieldKeys("vendors");

        Assert.Contains("customer_number", customerKeys);
        Assert.DoesNotContain("vendor_number", customerKeys);
        Assert.Contains("vendor_number", vendorKeys);
        Assert.DoesNotContain("customer_number", vendorKeys);
    }

    [Theory]
    [InlineData("Bad-Key")]
    [InlineData("1starts_with_digit")]
    [InlineData("has space")]
    [InlineData("")]
    public void Validate_RejectsMalformedFieldKeys(string key)
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(key: key),
            KnownPermissions);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == "CF_KEY_INVALID");
    }

    [Fact]
    public void Validate_RejectsMissingOrOverlongLabel()
    {
        var missing = CustomFieldDefinitionValidator.ValidateAndNormalize(Draft(label: "   "), KnownPermissions);
        Assert.Contains(missing.Issues, issue => issue.Code == "CF_LABEL_REQUIRED");

        var tooLong = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(label: new string('x', CustomFieldBounds.LabelMaxLength + 1)),
            KnownPermissions);
        Assert.Contains(tooLong.Issues, issue => issue.Code == "CF_LABEL_TOO_LONG");
    }

    [Fact]
    public void Validate_RejectsUnknownFieldType()
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(Draft(type: "money"), KnownPermissions);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == "CF_TYPE_INVALID");
    }

    [Fact]
    public void Validate_SelectRequiresOptionsAndRejectsDuplicatesOrBlankValues()
    {
        var missing = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "select"),
            KnownPermissions);
        Assert.Contains(missing.Issues, issue => issue.Code == "CF_OPTIONS_REQUIRED");

        var duplicate = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "select", options: [new("a", "A"), new("a", "Again")]),
            KnownPermissions);
        Assert.Contains(duplicate.Issues, issue => issue.Code == "CF_OPTIONS_DUPLICATE");

        var blank = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "select", options: [new("  ", "Blank")]),
            KnownPermissions);
        Assert.Contains(blank.Issues, issue => issue.Code == "CF_OPTIONS_VALUE_BLANK");
    }

    [Fact]
    public void Validate_SelectNormalizesOptionLabelsToValueWhenBlank()
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "select", options: [new(" gold ", "  "), new("silver", "Silver")]),
            KnownPermissions);

        Assert.True(result.IsValid);
        Assert.Equal(2, result.Normalized!.Options.Count);
        Assert.Equal(new CustomFieldOption("gold", "gold"), result.Normalized.Options[0]);
        Assert.Equal(new CustomFieldOption("silver", "Silver"), result.Normalized.Options[1]);
    }

    [Fact]
    public void Validate_RejectsOptionsOnNonSelectTypes()
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "text", options: [new("a", "A")]),
            KnownPermissions);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == "CF_OPTIONS_NOT_APPLICABLE");
    }

    [Fact]
    public void Validate_RejectsValidationRulesThatDoNotApplyToTheType()
    {
        var patternOnTextarea = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "textarea", rules: new CustomFieldValidationRules { Pattern = "^a$" }),
            KnownPermissions);
        Assert.Contains(patternOnTextarea.Issues, issue => issue.Code == "CF_VALIDATION_NOT_APPLICABLE");

        var maxLengthOnNumber = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "number", rules: new CustomFieldValidationRules { MaxLength = 10 }),
            KnownPermissions);
        Assert.Contains(maxLengthOnNumber.Issues, issue => issue.Code == "CF_VALIDATION_NOT_APPLICABLE");

        var precisionOnText = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "text", rules: new CustomFieldValidationRules { Precision = 4 }),
            KnownPermissions);
        Assert.Contains(precisionOnText.Issues, issue => issue.Code == "CF_VALIDATION_NOT_APPLICABLE");

        var minOnBoolean = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "boolean", rules: new CustomFieldValidationRules { Min = "1" }),
            KnownPermissions);
        Assert.Contains(minOnBoolean.Issues, issue => issue.Code == "CF_VALIDATION_NOT_APPLICABLE");
    }

    [Fact]
    public void Validate_RejectsInvalidPatternAndOverlongPattern()
    {
        var invalid = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(rules: new CustomFieldValidationRules { Pattern = "[unclosed" }),
            KnownPermissions);
        Assert.Contains(invalid.Issues, issue => issue.Code == "CF_VALIDATION_PATTERN_INVALID");

        var tooLong = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(rules: new CustomFieldValidationRules { Pattern = new string('a', CustomFieldBounds.PatternMaxLength + 1) }),
            KnownPermissions);
        Assert.Contains(tooLong.Issues, issue => issue.Code == "CF_VALIDATION_PATTERN_TOO_LONG");
    }

    [Fact]
    public void Validate_RejectsMinGreaterThanMaxAndMalformedBounds()
    {
        var reversedNumber = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "number", rules: new CustomFieldValidationRules { Min = "5", Max = "1" }),
            KnownPermissions);
        Assert.Contains(reversedNumber.Issues, issue => issue.Code == "CF_VALIDATION_MINMAX_RANGE");

        var badDecimal = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "decimal", rules: new CustomFieldValidationRules { Min = "1.2.3" }),
            KnownPermissions);
        Assert.Contains(badDecimal.Issues, issue => issue.Code == "CF_VALIDATION_MINMAX_INVALID");

        var nonIntegerNumber = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "number", rules: new CustomFieldValidationRules { Min = "1.5" }),
            KnownPermissions);
        Assert.Contains(nonIntegerNumber.Issues, issue => issue.Code == "CF_VALIDATION_MINMAX_INVALID");
    }

    [Fact]
    public void Validate_DecimalBoundsOutOfRangeOrScaleAbovePrecision()
    {
        var badPrecision = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "decimal", rules: new CustomFieldValidationRules { Precision = 19 }),
            KnownPermissions);
        Assert.Contains(badPrecision.Issues, issue => issue.Code == "CF_VALIDATION_PRECISION_RANGE");

        var badScale = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "decimal", rules: new CustomFieldValidationRules { Scale = 7 }),
            KnownPermissions);
        Assert.Contains(badScale.Issues, issue => issue.Code == "CF_VALIDATION_SCALE_RANGE");

        var scaleAbovePrecision = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "decimal", rules: new CustomFieldValidationRules { Precision = 4, Scale = 5 }),
            KnownPermissions);
        Assert.Contains(scaleAbovePrecision.Issues, issue => issue.Code == "CF_VALIDATION_SCALE_EXCEEDS_PRECISION");
    }

    [Fact]
    public void Validate_TextMaxLengthBounds()
    {
        var zero = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(rules: new CustomFieldValidationRules { MaxLength = 0 }),
            KnownPermissions);
        Assert.Contains(zero.Issues, issue => issue.Code == "CF_VALIDATION_MAXLENGTH_RANGE");

        var aboveCap = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(rules: new CustomFieldValidationRules { MaxLength = CustomFieldBounds.MaxLengthUpperBound + 1 }),
            KnownPermissions);
        Assert.Contains(aboveCap.Issues, issue => issue.Code == "CF_VALIDATION_MAXLENGTH_RANGE");
    }

    [Fact]
    public void Validate_RejectsUnknownPermissionTokens()
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(writePermission: "nonexistent.token"),
            KnownPermissions);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue =>
            issue.Code == "CF_PERMISSION_UNKNOWN" && issue.Message.Contains("write_permission"));
    }

    [Fact]
    public void Validate_ChecksDefaultValueAgainstTypeAndRules()
    {
        var badNumber = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "number", rules: new CustomFieldValidationRules { DefaultValue = "abc" }),
            KnownPermissions);
        Assert.Contains(badNumber.Issues, issue => issue.Code == "CF_DEFAULT_VALUE_INVALID");

        var selectOutsideOptions = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "select",
                options: [new("a", "A")],
                rules: new CustomFieldValidationRules { DefaultValue = "z" }),
            KnownPermissions);
        Assert.Contains(selectOutsideOptions.Issues, issue => issue.Code == "CF_DEFAULT_VALUE_INVALID");

        var badBoolean = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "boolean", rules: new CustomFieldValidationRules { DefaultValue = "yes" }),
            KnownPermissions);
        Assert.Contains(badBoolean.Issues, issue => issue.Code == "CF_DEFAULT_VALUE_INVALID");

        var badDate = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "date", rules: new CustomFieldValidationRules { DefaultValue = "2026-02-30" }),
            KnownPermissions);
        Assert.Contains(badDate.Issues, issue => issue.Code == "CF_DEFAULT_VALUE_INVALID");

        var valid = CustomFieldDefinitionValidator.ValidateAndNormalize(
            Draft(type: "number",
                rules: new CustomFieldValidationRules { Min = "0", Max = "10", DefaultValue = "7" }),
            KnownPermissions);
        Assert.True(valid.IsValid);
        Assert.Equal("7", valid.Normalized!.Validation.DefaultValue);
    }

    [Fact]
    public void Validate_NullDraftReportsSingleRequiredIssue()
    {
        var result = CustomFieldDefinitionValidator.ValidateAndNormalize(null, KnownPermissions);

        Assert.False(result.IsValid);
        var issue = Assert.Single(result.Issues);
        Assert.Equal("CF_DRAFT_REQUIRED", issue.Code);
    }

    private static CustomFieldDefinitionDraft Draft(
        string entity = "customers",
        string key = "loyalty_tier",
        string label = "Loyalty tier",
        string type = "text",
        IReadOnlyList<CustomFieldOption>? options = null,
        CustomFieldValidationRules? rules = null,
        string? readPermission = null,
        string? writePermission = null) =>
        new(
            entity,
            key,
            label,
            type,
            options ?? Array.Empty<CustomFieldOption>(),
            rules ?? new CustomFieldValidationRules(),
            readPermission,
            writePermission,
            DisplayOrder: 0,
            IsActive: true);
}

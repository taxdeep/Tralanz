using System.Text.Json;
using Citus.Accounting.Application.CustomFields;

namespace Citus.Accounting.Application.Tests;

/// <summary>
/// P2.1 server-authoritative value validation per field type: text / textarea,
/// number, decimal (string form), date, boolean, select, plus defaultValue
/// normalization.
/// </summary>
public sealed class CustomFieldValueValidatorTests
{
    // ------------------------------------------------------------------
    // text / textarea
    // ------------------------------------------------------------------

    [Fact]
    public void Text_AcceptsStringWithinMaxLengthAndRejectsOverflow()
    {
        var rules = new CustomFieldValidationRules { MaxLength = 5 };

        var valid = Check("text", rules, Json("hello"));
        Assert.True(valid.IsValid);
        Assert.Equal("hello", valid.Normalized!.Value.GetString());

        var tooLong = Check("text", rules, Json("hello!"));
        Assert.False(tooLong.IsValid);
        Assert.Equal("CF_VALUE_TOO_LONG", tooLong.ErrorCode);

        var wrongType = Check("text", rules, Json(42));
        Assert.Equal("CF_VALUE_TYPE", wrongType.ErrorCode);
    }

    [Fact]
    public void Text_EmptyOrNullClearsTheValue()
    {
        var rules = new CustomFieldValidationRules { MaxLength = 10 };

        Assert.True(Check("text", rules, Json(string.Empty)).Normalized is null);
        Assert.True(Check("text", rules, Json(string.Empty)).IsValid);
        Assert.True(Check("text", rules, Json<object?>(null)).IsValid);
        Assert.True(Check("text", rules, Json<object?>(null)).Normalized is null);
    }

    [Fact]
    public void Text_PatternMismatchIsRejected()
    {
        var rules = new CustomFieldValidationRules { MaxLength = 20, Pattern = "^[A-Z]{3}-[0-9]+$" };

        Assert.True(Check("text", rules, Json("ABC-123")).IsValid);
        Assert.Equal("CF_VALUE_PATTERN", Check("text", rules, Json("abc-123")).ErrorCode);
    }

    [Fact]
    public void Textarea_UsesTextareaDefaultMaxLengthAndIgnoresPattern()
    {
        var rules = new CustomFieldValidationRules();

        Assert.True(Check("textarea", rules, Json(new string('a', CustomFieldBounds.TextareaDefaultMaxLength))).IsValid);
        Assert.Equal(
            "CF_VALUE_TOO_LONG",
            Check("textarea", rules, Json(new string('a', CustomFieldBounds.TextareaDefaultMaxLength + 1))).ErrorCode);
    }

    // ------------------------------------------------------------------
    // number
    // ------------------------------------------------------------------

    [Fact]
    public void Number_RequiresIntegerJsonNumberAndEnforcesBounds()
    {
        var rules = new CustomFieldValidationRules { Min = "1", Max = "10" };

        Assert.Equal(7L, Check("number", rules, Json(7)).Normalized!.Value.GetInt64());
        Assert.Equal("CF_VALUE_OUT_OF_RANGE", Check("number", rules, Json(0)).ErrorCode);
        Assert.Equal("CF_VALUE_OUT_OF_RANGE", Check("number", rules, Json(11)).ErrorCode);
        Assert.Equal("CF_VALUE_TYPE", Check("number", rules, Json("7")).ErrorCode);
        Assert.Equal("CF_VALUE_TYPE", Check("number", rules, Json(1.5m)).ErrorCode);
    }

    // ------------------------------------------------------------------
    // decimal
    // ------------------------------------------------------------------

    [Fact]
    public void Decimal_AcceptsPlainStringAndNormalizes()
    {
        var rules = new CustomFieldValidationRules { Precision = 8, Scale = 2 };

        var valid = Check("decimal", rules, Json("123.45"));
        Assert.True(valid.IsValid);
        Assert.Equal("123.45", valid.Normalized!.Value.GetString());

        Assert.Equal("CF_VALUE_TYPE", Check("decimal", rules, Json(123.45m)).ErrorCode);
        Assert.Equal("CF_VALUE_DECIMAL_FORMAT", Check("decimal", rules, Json("1e3")).ErrorCode);
        Assert.Equal("CF_VALUE_DECIMAL_FORMAT", Check("decimal", rules, Json("abc")).ErrorCode);
    }

    [Fact]
    public void Decimal_EnforcesScaleAndIntegerDigits()
    {
        var rules = new CustomFieldValidationRules { Precision = 5, Scale = 2 };

        Assert.Equal("CF_VALUE_SCALE", Check("decimal", rules, Json("1.234")).ErrorCode);
        // 3 integer digits > precision - scale (5 - 2 = 3 is allowed, 4 is not)
        Assert.True(Check("decimal", rules, Json("123.45")).IsValid);
        Assert.Equal("CF_VALUE_PRECISION", Check("decimal", rules, Json("1234.5")).ErrorCode);
    }

    [Fact]
    public void Decimal_EnforcesMinMaxAndClearsOnEmptyString()
    {
        var rules = new CustomFieldValidationRules { Precision = 8, Scale = 2, Min = "0", Max = "100.50" };

        Assert.True(Check("decimal", rules, Json("0")).IsValid);
        Assert.True(Check("decimal", rules, Json("100.5")).IsValid);
        Assert.Equal("CF_VALUE_OUT_OF_RANGE", Check("decimal", rules, Json("-0.01")).ErrorCode);
        Assert.Equal("CF_VALUE_OUT_OF_RANGE", Check("decimal", rules, Json("100.51")).ErrorCode);

        var cleared = Check("decimal", rules, Json("   "));
        Assert.True(cleared.IsValid);
        Assert.Null(cleared.Normalized);
    }

    // ------------------------------------------------------------------
    // date / boolean / select
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("2026-01-31", true)]
    [InlineData("2024-02-29", true)]
    [InlineData("2026-02-30", false)]
    [InlineData("31/01/2026", false)]
    [InlineData("2026-1-5", false)]
    public void Date_RequiresStrictIsoFormat(string input, bool expectedValid)
    {
        var check = Check("date", new CustomFieldValidationRules(), Json(input));

        Assert.Equal(expectedValid, check.IsValid);
        if (!expectedValid)
        {
            Assert.Equal("CF_VALUE_DATE_FORMAT", check.ErrorCode);
        }
    }

    [Fact]
    public void Date_RejectsNonStringValues()
    {
        Assert.Equal("CF_VALUE_TYPE", Check("date", new CustomFieldValidationRules(), Json(20260131)).ErrorCode);
    }

    [Fact]
    public void Boolean_RequiresJsonBoolean()
    {
        var rules = new CustomFieldValidationRules();

        Assert.True(Check("boolean", rules, Json(true)).Normalized!.Value.GetBoolean());
        Assert.False(Check("boolean", rules, Json(false)).Normalized!.Value.GetBoolean());
        Assert.Equal("CF_VALUE_TYPE", Check("boolean", rules, Json("true")).ErrorCode);
    }

    [Fact]
    public void Select_RequiresValueFromOptions()
    {
        var options = new[] { new CustomFieldOption("gold", "Gold"), new CustomFieldOption("silver", "Silver") };
        var rules = new CustomFieldValidationRules();

        var valid = CustomFieldValueValidator.Check("select", options, rules, Json(" silver "));
        Assert.True(valid.IsValid);
        Assert.Equal("silver", valid.Normalized!.Value.GetString());

        var notAllowed = CustomFieldValueValidator.Check("select", options, rules, Json("bronze"));
        Assert.Equal("CF_VALUE_OPTION", notAllowed.ErrorCode);

        var cleared = CustomFieldValueValidator.Check("select", options, rules, Json(string.Empty));
        Assert.True(cleared.IsValid);
        Assert.Null(cleared.Normalized);
    }

    [Fact]
    public void UnknownTypeIsRejected()
    {
        var check = Check("money", new CustomFieldValidationRules(), Json("10"));

        Assert.Equal("CF_VALUE_TYPE", check.ErrorCode);
    }

    // ------------------------------------------------------------------
    // defaultValue normalization
    // ------------------------------------------------------------------

    [Fact]
    public void DefaultValue_NormalizesPerType()
    {
        Assert.True(CustomFieldValueValidator.TryNormalizeDefaultValue(
            "number", Array.Empty<CustomFieldOption>(), new CustomFieldValidationRules(), " 42 ", out var number, out _));
        Assert.Equal(42L, number!.Value.GetInt64());

        Assert.True(CustomFieldValueValidator.TryNormalizeDefaultValue(
            "boolean", Array.Empty<CustomFieldOption>(), new CustomFieldValidationRules(), "true", out var flag, out _));
        Assert.True(flag!.Value.GetBoolean());

        Assert.True(CustomFieldValueValidator.TryNormalizeDefaultValue(
            "date", Array.Empty<CustomFieldOption>(), new CustomFieldValidationRules(), "2026-01-15", out var date, out _));
        Assert.Equal("2026-01-15", date!.Value.GetString());

        Assert.False(CustomFieldValueValidator.TryNormalizeDefaultValue(
            "boolean", Array.Empty<CustomFieldOption>(), new CustomFieldValidationRules(), "banana", out _, out var error));
        Assert.NotNull(error);

        Assert.True(CustomFieldValueValidator.TryNormalizeDefaultValue(
            "text", Array.Empty<CustomFieldOption>(), new CustomFieldValidationRules(), "   ", out var empty, out _));
        Assert.Null(empty);
    }

    private static CustomFieldValueCheck Check(string fieldType, CustomFieldValidationRules rules, JsonElement value) =>
        CustomFieldValueValidator.Check(fieldType, Array.Empty<CustomFieldOption>(), rules, value);

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);
}

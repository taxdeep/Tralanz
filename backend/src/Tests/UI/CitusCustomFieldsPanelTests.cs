using Bunit;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Patterns;

namespace Tests.UI;

/// <summary>
/// P2.1 <see cref="CitusCustomFieldsPanel"/> render contract: only passed-in
/// fields render, non-writable / read-only fields are disabled, field errors
/// surface, and edits raise a copied DraftChanged dictionary.
/// </summary>
public sealed class CitusCustomFieldsPanelTests : BunitContext
{
    [Fact]
    public void EmptyFieldListRendersNothing()
    {
        var cut = Render<CitusCustomFieldsPanel>(p => p
            .Add(x => x.Fields, Array.Empty<CustomFieldFieldSummary>()));

        Assert.True(string.IsNullOrWhiteSpace(cut.Markup));
    }

    [Fact]
    public void RendersVisibleFieldsWithTypeSpecificControls()
    {
        var fields = new[]
        {
            Field("tier", "Loyalty tier", CustomFieldTypes.Text),
            Field("notes", "Notes", CustomFieldTypes.Textarea),
            Field("seats", "Seats", CustomFieldTypes.Number),
            Field("credit", "Credit limit", CustomFieldTypes.Decimal),
            Field("renewal", "Renewal date", CustomFieldTypes.Date),
            Field("vip", "VIP", CustomFieldTypes.Boolean),
            Field("region", "Region", CustomFieldTypes.Select, options: [new("north", "North"), new("south", "South")]),
        };

        var cut = Render<CitusCustomFieldsPanel>(p => p
            .Add(x => x.Fields, fields)
            .Add(x => x.Draft, new Dictionary<string, string?>
            {
                ["tier"] = "gold",
                ["region"] = "north",
                ["vip"] = "true",
            }));

        Assert.Contains("Loyalty tier", cut.Markup);
        Assert.Equal("gold", cut.Find("input[data-citus-custom-field='tier']").GetAttribute("value"));
        Assert.NotNull(cut.Find("textarea[data-citus-custom-field='notes']"));
        Assert.Equal("numeric", cut.Find("input[data-citus-custom-field='seats']").GetAttribute("inputmode"));
        Assert.Equal("decimal", cut.Find("input[data-citus-custom-field='credit']").GetAttribute("inputmode"));
        Assert.Equal("date", cut.Find("input[data-citus-custom-field='renewal']").GetAttribute("type"));

        var vip = cut.Find("select[data-citus-custom-field='vip']");
        Assert.Equal(3, vip.QuerySelectorAll("option").Length);

        var region = cut.Find("select[data-citus-custom-field='region']");
        Assert.Equal(3, region.QuerySelectorAll("option").Length); // blank + 2 options
        Assert.Contains("North", region.TextContent);
    }

    [Fact]
    public void NonWritableAndReadOnlyFieldsAreDisabled()
    {
        var fields = new[]
        {
            Field("tier", "Loyalty tier", CustomFieldTypes.Text, canWrite: true),
            Field("locked", "Locked note", CustomFieldTypes.Text, canWrite: false),
        };

        var editable = Render<CitusCustomFieldsPanel>(p => p.Add(x => x.Fields, fields));
        Assert.Null(editable.Find("input[data-citus-custom-field='tier']").GetAttribute("disabled"));
        Assert.NotNull(editable.Find("input[data-citus-custom-field='locked']").GetAttribute("disabled"));

        var readOnly = Render<CitusCustomFieldsPanel>(p => p
            .Add(x => x.Fields, fields)
            .Add(x => x.ReadOnly, true));
        Assert.NotNull(readOnly.Find("input[data-citus-custom-field='tier']").GetAttribute("disabled"));
        Assert.NotNull(readOnly.Find("input[data-citus-custom-field='locked']").GetAttribute("disabled"));
    }

    [Fact]
    public void FieldErrorsAreRenderedNextToTheirField()
    {
        var cut = Render<CitusCustomFieldsPanel>(p => p
            .Add(x => x.Fields, [Field("tier", "Loyalty tier", CustomFieldTypes.Text)])
            .Add(x => x.Errors, new Dictionary<string, string> { ["tier"] = "'Loyalty tier' is required." }));

        Assert.Contains("'Loyalty tier' is required.", cut.Markup);
    }

    [Fact]
    public void EditingAnInputRaisesDraftChangedWithACopy()
    {
        var original = new Dictionary<string, string?> { ["tier"] = "gold", ["region"] = "north" };
        Dictionary<string, string?>? captured = null;

        var cut = Render<CitusCustomFieldsPanel>(p => p
            .Add(x => x.Fields, [Field("tier", "Loyalty tier", CustomFieldTypes.Text)])
            .Add(x => x.Draft, original)
            .Add(x => x.DraftChanged, (Dictionary<string, string?> next) => captured = next));

        cut.Find("input[data-citus-custom-field='tier']").Input("platinum");

        Assert.NotNull(captured);
        Assert.Equal("platinum", captured!["tier"]);
        Assert.Equal("north", captured["region"]);
        // The parent-owned dictionary instance is never mutated in place.
        Assert.Equal("gold", original["tier"]);
    }

    private static CustomFieldFieldSummary Field(
        string key,
        string label,
        string fieldType,
        bool canWrite = true,
        IReadOnlyList<CustomFieldOption>? options = null) =>
        new()
        {
            FieldKey = key,
            Label = label,
            FieldType = fieldType,
            Options = options ?? Array.Empty<CustomFieldOption>(),
            Validation = new CustomFieldValidation(),
            CanWrite = canWrite,
        };
}

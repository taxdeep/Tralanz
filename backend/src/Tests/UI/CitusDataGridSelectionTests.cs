using Bunit;
using Citus.Ui.Shared.Patterns;
using Microsoft.AspNetCore.Components;
using Radzen;
using Radzen.Blazor;
using Tests.UI.TestComponents;

namespace Tests.UI;

/// <summary>
/// P1.1 smoke tests for <see cref="CitusDataGrid{TItem}"/>:
/// multi-select pass-through to Radzen's grid is the contract the P1.4
/// Bills/JE bulk-export work will rely on.
/// </summary>
/// <remarks>
/// Radzen 6 binds selected rows through <c>Value</c> / <c>ValueChanged</c>.
/// The wrapper must keep mapping <c>SelectedItems</c> /
/// <c>SelectedItemsChanged</c> onto that pair — earlier it forwarded
/// <c>SelectedItems</c> verbatim, which Radzen swallowed via unmatched
/// attributes (no row highlighting, no callback).
/// </remarks>
public sealed class CitusDataGridSelectionTests : BunitContext
{
    private sealed class Row
    {
        public Guid Id { get; init; } = Guid.NewGuid();

        public string Name { get; init; } = string.Empty;
    }

    private static Row[] SampleRows() =>
    [
        new() { Name = "Alpha" },
        new() { Name = "Bravo" },
        new() { Name = "Charlie" },
    ];

    [Fact]
    public void Default_CitusDataGrid_PassesSingleSelectionToRadzenGrid()
    {
        var rows = SampleRows();
        var cut = Render<CitusDataGrid<Row>>(p => p.Add(x => x.Data, rows));

        var grid = cut.FindComponent<RadzenDataGrid<Row>>();
        Assert.Equal(DataGridSelectionMode.Single, grid.Instance.SelectionMode);
        var root = cut.Find(".citus-radzen-grid");
        Assert.Contains("citus-radzen-grid", root.GetAttribute("class"));
    }

    [Fact]
    public void MultipleSelection_AppliesBoundSelectedItemsToTheGrid()
    {
        var rows = SampleRows();
        IList<Row> selected = new List<Row> { rows[0] };

        var cut = Render<GridSmokeHost<Row>>(p => p
            .Add(x => x.Data, rows)
            .Add(x => x.SelectionMode, DataGridSelectionMode.Multiple)
            .Add(x => x.SelectedItems, selected)
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IList<Row>>(this, list => selected = list))
            .Add(x => x.PageSize, 10));

        var grid = cut.FindComponent<RadzenDataGrid<Row>>();
        Assert.Equal(DataGridSelectionMode.Multiple, grid.Instance.SelectionMode);
        Assert.Contains("test-grid", cut.Find(".citus-radzen-grid").GetAttribute("class"));
        // Radzen 6 binds selected rows via Value/ValueChanged; the wrapper must
        // map SelectedItems onto Value (not forward it as an unknown attribute).
        Assert.Same(selected, grid.Instance.Value);

        // Radzen marks selected rows with rz-state-highlight. If SelectedItems
        // were swallowed as an unmatched attribute, nothing would highlight.
        var highlighted = cut.FindAll("tbody tr.rz-state-highlight");
        var row = Assert.Single(highlighted);
        Assert.Contains("Alpha", row.TextContent);
    }

    [Fact]
    public async Task MultipleSelection_SelectRowFlowsBackThroughSelectedItemsChanged()
    {
        var rows = SampleRows();
        IList<Row> selected = new List<Row> { rows[0] };

        var cut = Render<GridSmokeHost<Row>>(p => p
            .Add(x => x.Data, rows)
            .Add(x => x.SelectionMode, DataGridSelectionMode.Multiple)
            .Add(x => x.SelectedItems, selected)
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IList<Row>>(this, list => selected = list))
            .Add(x => x.PageSize, 10));

        var grid = cut.FindComponent<RadzenDataGrid<Row>>();
        // Simulate Radzen raising its ValueChanged (selection changed inside the
        // grid) and verify the wrapper relays it to SelectedItemsChanged.
        var updated = new List<Row> { rows[0], rows[1] };
        await cut.InvokeAsync(() => grid.Instance.ValueChanged.InvokeAsync(updated));

        Assert.Same(updated, selected);
        Assert.Contains(rows[0], selected);
        Assert.Contains(rows[1], selected);
        Assert.DoesNotContain(rows[2], selected);
    }

    [Fact]
    public void ClearingBoundSelectedItems_ClearsHighlightedRows()
    {
        var rows = SampleRows();
        IList<Row> selected = new List<Row> { rows[0] };

        var cut = Render<GridSmokeHost<Row>>(p => p
            .Add(x => x.Data, rows)
            .Add(x => x.SelectionMode, DataGridSelectionMode.Multiple)
            .Add(x => x.SelectedItems, selected)
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IList<Row>>(this, list => selected = list))
            .Add(x => x.PageSize, 10));
        Assert.Single(cut.FindAll("tbody tr.rz-state-highlight"));

        // P1.4 list pages replace SelectedItems on reload and on "Clear";
        // Radzen must drop the highlight when the bound Value is replaced.
        cut.Render(p => p
            .Add(x => x.Data, rows)
            .Add(x => x.SelectionMode, DataGridSelectionMode.Multiple)
            .Add(x => x.SelectedItems, new List<Row>())
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IList<Row>>(this, list => selected = list))
            .Add(x => x.PageSize, 10));

        Assert.Empty(cut.FindAll("tbody tr.rz-state-highlight"));
    }

    [Fact]
    public void SingleSelection_DoesNotRenderSelectionCheckboxes()
    {
        var cut = Render<CitusDataGrid<Row>>(p => p.Add(x => x.Data, SampleRows()));

        Assert.Empty(cut.FindAll("input[type=\"checkbox\"]"));
    }

    [Fact]
    public void MultipleSelection_RendersHeaderAndRowCheckboxes()
    {
        var cut = Render<GridSmokeHost<Row>>(p => p
            .Add(x => x.Data, SampleRows())
            .Add(x => x.SelectionMode, DataGridSelectionMode.Multiple)
            .Add(x => x.PageSize, 10));

        Assert.Single(cut.FindAll("thead input[type=\"checkbox\"]"));
        Assert.Equal(3, cut.FindAll("tbody input[type=\"checkbox\"]").Count);
        // Row-click selection is off for multiple selection so links stay navigation-only.
        var grid = cut.FindComponent<RadzenDataGrid<Row>>();
        Assert.False(grid.Instance.AllowRowSelectOnRowClick);
    }

    [Fact]
    public void RowCheckbox_TogglesBoundSelectedItems()
    {
        var rows = SampleRows();
        IList<Row> selected = new List<Row>();

        var cut = Render<GridSmokeHost<Row>>(p => p
            .Add(x => x.Data, rows)
            .Add(x => x.SelectionMode, DataGridSelectionMode.Multiple)
            .Add(x => x.SelectedItems, selected)
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IList<Row>>(this, list => selected = list))
            .Add(x => x.PageSize, 10));

        cut.FindAll("tbody input[type=\"checkbox\"]")[1].Change(true);
        Assert.Single(selected);
        Assert.Contains(rows[1], selected);

        cut.FindAll("tbody input[type=\"checkbox\"]")[0].Change(true);
        Assert.Equal(2, selected.Count);
        Assert.Contains(rows[0], selected);

        cut.FindAll("tbody input[type=\"checkbox\"]")[1].Change(false);
        Assert.Single(selected);
        Assert.Contains(rows[0], selected);
    }

    [Fact]
    public void HeaderCheckbox_SelectsAllThenClearsAll()
    {
        var rows = SampleRows();
        IList<Row> selected = new List<Row>();

        var cut = Render<GridSmokeHost<Row>>(p => p
            .Add(x => x.Data, rows)
            .Add(x => x.SelectionMode, DataGridSelectionMode.Multiple)
            .Add(x => x.SelectedItems, selected)
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IList<Row>>(this, list => selected = list))
            .Add(x => x.PageSize, 10));

        cut.Find("thead input[type=\"checkbox\"]").Change(true);
        Assert.Equal(rows.Length, selected.Count);

        cut.Find("thead input[type=\"checkbox\"]").Change(false);
        Assert.Empty(selected);
    }
}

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
}

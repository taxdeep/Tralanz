using Bunit;
using Citus.Business.Blazor.Components.Features.Reports;
using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Business;
using Citus.Ui.Shared.Reports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// Document-style aging and statement reports: the figures shown are the
/// figures the aging view carries (no re-computation in the UI), party groups
/// collapse to their total, and the statement agrees with its party's row.
/// </summary>
public sealed class LedgerReportLayoutTests : BunitContext
{
    private static readonly DateOnly AsOf = new(2026, 12, 31);

    public LedgerReportLayoutTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var shell = new BusinessShellState();
        shell.ApplySessionContext(new BusinessSessionContextSummary
        {
            User = new BusinessUserSummary
            {
                Id = UserId.FromOrdinal(1),
                DisplayName = "Report Tester",
                Email = "reports@example.test",
                Username = "reports",
            },
            ActiveCompany = new BusinessCompanySummary
            {
                Id = CompanyId.FromOrdinal(1),
                CompanyCode = "C000001",
                CompanyName = "Ledger Co",
                BaseCurrencyCode = "CAD",
                MultiCurrencyEnabled = true,
            },
        });
        Services.AddSingleton(shell);
        Services.AddSingleton(new ReportExportClient(
            new HttpClient { BaseAddress = new Uri("http://localhost/") },
            NullLogger<ReportExportClient>.Instance));
    }

    [Fact]
    public void AgingSummaryShowsOneRowPerPartyAndTheViewTotals()
    {
        var cut = Render<AgingReport>(p => p
            .Add(x => x.View, SampleView())
            .Add(x => x.Title, "A/R Aging Summary")
            .Add(x => x.PartyLabel, "Customer")
            .Add(x => x.AsOf, AsOf));

        Assert.Contains("Ledger Co", cut.Find(".citus-report-doc__company").TextContent);
        Assert.Equal("Customer", cut.Find(".citus-report-table__label-col").TextContent.Trim());

        var acme = RowCells(cut, "Acme Ltd");
        Assert.Equal(["Acme Ltd", "100.00", "", "", "", "", "100.00"], acme);

        var total = cut.Find(".citus-report-table__row--summary").QuerySelectorAll("td").Select(td => td.TextContent.Trim()).ToArray();
        Assert.Equal(["Total", "100.00", "250.00", "", "", "", "350.00"], total.Select(t => t == "0.00" ? "" : t));
        Assert.Empty(cut.FindAll(".citus-stat-card"));
    }

    [Fact]
    public void AgingDetailGroupsItemsUnderPartyAndCollapsesToTheTotal()
    {
        var cut = Render<AgingDetailReport>(p => p
            .Add(x => x.View, SampleView())
            .Add(x => x.PartyLabel, "Customer")
            .Add(x => x.AsOf, AsOf));

        Assert.Contains(cut.FindAll("td"), td => td.TextContent.Trim() == "Total for Borealis Inc");
        Assert.Contains("145.00 USD", cut.Markup);

        cut.Find("button[aria-label='Collapse Borealis Inc']").Click();

        Assert.DoesNotContain(cut.FindAll("td"), td => td.TextContent.Trim() == "Total for Borealis Inc");
        Assert.DoesNotContain("INV-2", cut.Markup);
        var group = cut.Find("button[aria-label='Expand Borealis Inc']").Closest("tr")!;
        Assert.Equal("250.00", group.QuerySelectorAll("td").Last().TextContent.Trim());

        cut.FindAll(".citus-report-doc__tool").First(b => b.TextContent.Trim() == "Expand all").Click();
        Assert.Contains("INV-2", cut.Markup);
    }

    [Fact]
    public void StatementTotalsMatchThePartyRow()
    {
        var view = SampleView();
        var party = view.PartyRows.Single(p => p.DisplayName == "Borealis Inc");
        var cut = Render<StatementReport>(p => p
            .Add(x => x.Title, "Customer Statement")
            .Add(x => x.PartyLabel, "Customer")
            .Add(x => x.HasParty, true)
            .Add(x => x.PartyName, party.DisplayName)
            .Add(x => x.BaseCurrencyCode, "CAD")
            .Add(x => x.AsOf, AsOf)
            .Add(x => x.Party, party)
            .Add(x => x.Items, view.OpenItemRows.Where(i => i.PartyEntityNumber == party.EntityNumber).ToList()));

        Assert.Contains("Borealis Inc · As of", cut.Find(".citus-report-doc__period").TextContent);
        var summaries = cut.FindAll(".citus-report-table__row--summary");
        Assert.Equal("250.00", summaries[0].QuerySelectorAll("td").Last().TextContent.Trim());
        Assert.Equal("Total open balance", summaries[1].QuerySelector("td")!.TextContent.Trim());
        Assert.Equal("250.00", summaries[1].QuerySelectorAll("td").Last().TextContent.Trim());
    }

    [Fact]
    public void StatementWithoutPartyAsksForOne()
    {
        var cut = Render<StatementReport>(p => p
            .Add(x => x.PartyLabel, "Vendor")
            .Add(x => x.AsOf, AsOf));

        Assert.Contains("Pick a vendor to see their open items.", cut.Find(".citus-report-doc__empty").TextContent);
    }

    private static string[] RowCells(IRenderedComponent<AgingReport> cut, string label) =>
        cut.FindAll("tr")
            .First(tr => tr.QuerySelector("td")?.TextContent.Trim() == label)
            .QuerySelectorAll("td")
            .Select(td => td.TextContent.Trim())
            .ToArray();

    private static AgingReportView SampleView()
    {
        var acme = new AgingPartyRow("Acme Ltd", "CU-1", true, null, 100m, 0m, 0m, 0m, 0m, 100m);
        var borealis = new AgingPartyRow("Borealis Inc", "CU-2", true, new DateOnly(2026, 12, 1), 0m, 250m, 0m, 0m, 0m, 250m);
        return new AgingReportView(
            AsOf, "CAD", 2, 3, 350m, 250m, 100m, 250m, 0m, 0m, 0m,
            [acme, borealis],
            [
                new AgingOpenItemRow("Acme Ltd", "CU-1", "INV-1", "invoice", Guid.NewGuid(), new DateOnly(2026, 12, 20), new DateOnly(2027, 1, 19), -19, "current", 100m, 100m, "CAD"),
                new AgingOpenItemRow("Borealis Inc", "CU-2", "INV-2", "invoice", Guid.NewGuid(), new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1), 30, "1_30", 50m, 50m, "CAD"),
                new AgingOpenItemRow("Borealis Inc", "CU-2", "INV-3", "invoice", Guid.NewGuid(), new DateOnly(2026, 11, 5), new DateOnly(2026, 12, 5), 26, "1_30", 200m, 145m, "USD"),
            ]);
    }
}

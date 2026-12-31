using Bunit;
using Citus.Business.Blazor.Components.Layout;
using Citus.Business.Blazor.State;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.UI;

/// <summary>
/// Secondary navigation redesign (TRALANZ_SECONDARY_NAVIGATION_DESIGN.md):
/// the sidebar shows one row per module with a hover flyout, the secondary
/// bar shows the current module's items with the owning item active (also
/// on detail / edit routes), module flags hide gated modules, and the
/// create menu lists only live destinations.
/// </summary>
public sealed class NavigationShellTests : BunitContext
{
    private readonly BusinessShellState _shell = new();

    public NavigationShellTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton(_shell);
    }

    [Fact]
    public void SecondaryNavMarksOwningItemOnEditRoute()
    {
        NavigateTo("bills/11111111-1111-1111-1111-111111111111/edit");

        var cut = Render<BusinessSecondaryNav>();

        Assert.Equal("Purchases", cut.Find("nav.citus-secondary-nav").GetAttribute("aria-label"));
        Assert.Equal(7, cut.FindAll(".citus-secondary-nav__tab").Count);
        var active = cut.Find("[aria-current=page]");
        Assert.Equal("Bills", active.TextContent);
        Assert.Equal("bills", active.GetAttribute("href"));
    }

    [Fact]
    public void SecondaryNavFollowsNavigation()
    {
        NavigateTo("invoices");
        var cut = Render<BusinessSecondaryNav>();
        Assert.Equal("Invoices", cut.Find("[aria-current=page]").TextContent);

        NavigateTo("settings/tax-return");

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Accounting", cut.Find("nav.citus-secondary-nav").GetAttribute("aria-label"));
            Assert.Equal("Tax Returns", cut.Find("[aria-current=page]").TextContent);
        });
    }

    [Fact]
    public void SecondaryNavDrawsGroupDividers()
    {
        NavigateTo("chart-of-accounts");

        var cut = Render<BusinessSecondaryNav>();

        // books | tax | close
        Assert.Equal(2, cut.FindAll(".citus-secondary-nav__divider").Count);
    }

    [Theory]
    [InlineData("dashboard")]
    [InlineData("reports/profit-and-loss")]
    [InlineData("account/profile")]
    public void SecondaryNavIsAbsentForLeafAndModuleLessRoutes(string path)
    {
        NavigateTo(path);

        var cut = Render<BusinessSecondaryNav>();

        Assert.Empty(cut.FindAll(".citus-secondary-nav"));
    }

    [Fact]
    public void SidebarHighlightsOwningModuleAndPinsSettings()
    {
        NavigateTo("settings/year-end-pre-close");

        var cut = Render<BusinessNavMenu>();

        var active = cut.Find(".citus-nav-menu__link.active");
        Assert.Contains("Accounting", active.TextContent);
        Assert.Equal("chart-of-accounts", active.GetAttribute("href"));
        Assert.Contains("Settings", cut.Find(".citus-nav-menu__module--pinned").TextContent);
        Assert.Equal("Year-end Close", cut.Find(".citus-nav-flyout__link.is-active").TextContent);
    }

    [Fact]
    public void SidebarListsOneRowPerModuleAndFlyoutsOnlyForMultiItemModules()
    {
        NavigateTo("dashboard");

        var cut = Render<BusinessNavMenu>();

        // Tasks is a company-flag module and is off by default.
        var rows = cut.FindAll(".citus-nav-menu__module").Select(r => r.TextContent.Trim()).ToArray();
        Assert.Equal(8, rows.Length);
        Assert.DoesNotContain(rows, r => r.StartsWith("Tasks", StringComparison.Ordinal));
        // Dashboard and Reports are leaves: no flyout.
        Assert.Equal(6, cut.FindAll(".citus-nav-flyout").Count);
    }

    [Fact]
    public void EnablingTaskModuleAddsTasksRowLive()
    {
        NavigateTo("dashboard");
        var cut = Render<BusinessNavMenu>();

        _shell.ApplyModuleFlags(new Dictionary<string, bool> { ["task"] = true });

        cut.WaitForAssertion(() =>
            Assert.Contains(cut.FindAll(".citus-nav-menu__module"), r => r.TextContent.Contains("Tasks", StringComparison.Ordinal)));
    }

    [Fact]
    public void CreateMenuListsOnlyLiveDestinations()
    {
        var cut = Render<CreateNewButton>();

        Assert.Empty(cut.FindAll("button.citus-create-menu__item"));
        Assert.Equal(
            ["Sales", "Purchases", "Banking & Accounting", "Other"],
            cut.FindAll(".citus-create-menu__column-title").Select(t => t.TextContent).ToArray());
        var hrefs = cut.FindAll("a.citus-create-menu__item").Select(a => a.GetAttribute("href")).ToArray();
        Assert.Contains("/bank-deposits/new", hrefs);
        Assert.Contains("/bank-transfers/new", hrefs);
        Assert.DoesNotContain("/tasks/new", hrefs);
    }

    private void NavigateTo(string relative) =>
        Services.GetRequiredService<NavigationManager>().NavigateTo(relative);
}

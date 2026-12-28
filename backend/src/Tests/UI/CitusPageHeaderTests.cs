using Bunit;
using Citus.Ui.Shared.Pages;
using Citus.Ui.Shared.Patterns;

namespace Tests.UI;

/// <summary>
/// P1.1 smoke tests for <see cref="CitusPageHeader"/> — the single page
/// title block used by every panel-style list/workspace page.
/// </summary>
public sealed class CitusPageHeaderTests : BunitContext
{
    [Fact]
    public void RendersEyebrowTitleSubtitle()
    {
        var cut = Render<CitusPageHeader>(p => p
            .Add(x => x.Model, new PageHeaderModel
            {
                Eyebrow = "Accounting",
                Title = "Chart of Accounts",
                Subtitle = "Accounts available for posting",
            }));

        Assert.Equal("Accounting", cut.Find(".citus-page-header__eyebrow").TextContent.Trim());
        Assert.Equal("Chart of Accounts", cut.Find(".citus-page-header__title").TextContent.Trim());
        Assert.Equal("Accounts available for posting", cut.Find(".citus-page-header__subtitle").TextContent.Trim());
        Assert.Empty(cut.FindAll(".citus-page-header__title-line"));
        Assert.Empty(cut.FindAll(".citus-page-header__actions"));
    }

    [Fact]
    public void OmitsEmptyEyebrowAndSubtitle()
    {
        var cut = Render<CitusPageHeader>(p => p
            .Add(x => x.Model, new PageHeaderModel { Title = "Invoices" }));

        Assert.Equal("Invoices", cut.Find(".citus-page-header__title").TextContent.Trim());
        Assert.Empty(cut.FindAll(".citus-page-header__eyebrow"));
        Assert.Empty(cut.FindAll(".citus-page-header__subtitle"));
    }

    [Fact]
    public void RendersTitleSuffixAndActionsSlot()
    {
        var cut = Render<CitusPageHeader>(p => p
            .Add(x => x.Model, new PageHeaderModel { Title = "Bills" })
            .Add(x => x.TitleSuffix, builder => builder.AddMarkupContent(0, "<span data-test=\"suffix\">(draft)</span>"))
            .Add(x => x.Actions, builder => builder.AddMarkupContent(0, "<button data-test=\"new\">New bill</button>")));

        Assert.NotNull(cut.Find(".citus-page-header__title-line [data-test='suffix']"));
        Assert.NotNull(cut.Find(".citus-page-header__actions [data-test='new']"));
    }
}

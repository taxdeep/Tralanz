using Bunit;
using Citus.Business.Blazor.Components.Shared;
using Microsoft.AspNetCore.Components;

namespace Tests.UI;

/// <summary>
/// P1.1 component smoke tests for the shared document canvas chrome
/// (<see cref="TzDocToolbar"/> and <see cref="TzDocActionBar"/>).
/// Guards the baseline contract P1.2 relies on when migrating the last
/// two document pages onto tz-doc.
/// </summary>
public sealed class TzDocChromeTests : BunitContext
{
    [Fact]
    public void TzDocToolbar_RendersTitleSubtitleAndCustomActions()
    {
        var cut = Render<TzDocToolbar>(p => p
            .Add(x => x.Title, "Bill #1042")
            .Add(x => x.Subtitle, "Draft")
            .Add(x => x.Actions, builder => builder.AddMarkupContent(0, "<button data-test=\"save\">Save</button>")));

        Assert.Contains("tz-doc-toolbar__title", cut.Markup);
        Assert.Equal("Bill #1042", cut.Find(".tz-doc-toolbar__title").TextContent.Trim());
        Assert.Equal("Draft", cut.Find(".tz-doc-toolbar__sub").TextContent.Trim());
        Assert.Equal("save", cut.Find("[data-test='save']").GetAttribute("data-test"));
        // No BackHref => no back link rendered.
        Assert.Empty(cut.FindAll(".tz-doc-toolbar__actions a"));
    }

    [Fact]
    public void TzDocToolbar_RendersBackLinkWhenBackHrefProvided()
    {
        var cut = Render<TzDocToolbar>(p => p
            .Add(x => x.Title, "Bill #1042")
            .Add(x => x.BackHref, "/bills"));

        var link = Assert.Single(cut.FindAll(".tz-doc-toolbar__actions a"));
        Assert.Equal("/bills", link.GetAttribute("href"));
        Assert.Contains("citus-button", link.GetAttribute("class"));
        Assert.Contains("citus-button--ghost", link.GetAttribute("class"));
    }

    [Fact]
    public void TzDocToolbar_SuppressesBlankSubtitle()
    {
        var cut = Render<TzDocToolbar>(p => p
            .Add(x => x.Title, "Expense")
            .Add(x => x.Subtitle, "   "));

        Assert.Empty(cut.FindAll(".tz-doc-toolbar__sub"));
    }

    [Fact]
    public void TzDocActionBar_InvokesSaveAndReflectsState()
    {
        var clicks = 0;
        var cut = Render<TzDocActionBar>(p => p
            .Add(x => x.PrimaryLabel, "Post journal")
            .Add(x => x.OnSave, () => clicks++)
            .Add(x => x.ErrorHint, "Debits and credits must balance")
            .Add(x => x.LeftActions, builder => builder.AddMarkupContent(0, "<button data-test=\"discard\">Discard</button>")));

        Assert.Equal("Post journal", cut.Find(".tz-doc-action-bar .citus-button--primary").TextContent.Trim());
        Assert.Equal("Debits and credits must balance", cut.Find(".tz-doc-action-bar__hint").TextContent.Trim());
        Assert.NotNull(cut.Find("[data-test='discard']"));

        cut.Find(".tz-doc-action-bar .citus-button--primary").Click();
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void TzDocActionBar_DisabledPrimaryDoesNotInvokeSave()
    {
        var clicks = 0;
        var cut = Render<TzDocActionBar>(p => p
            .Add(x => x.PrimaryLabel, "Post")
            .Add(x => x.Disabled, true)
            .Add(x => x.OnSave, () => clicks++));

        var primary = cut.Find(".tz-doc-action-bar .citus-button--primary");
        Assert.True(primary.HasAttribute("disabled"));
        primary.Click();
        Assert.Equal(0, clicks);
    }

    [Fact]
    public void TzDocActionBar_SavingMarksPrimaryAsDisabledAndLoading()
    {
        var cut = Render<TzDocActionBar>(p => p
            .Add(x => x.PrimaryLabel, "Saving…")
            .Add(x => x.IsSaving, true));

        var primary = cut.Find(".tz-doc-action-bar .citus-button--primary");
        Assert.True(primary.HasAttribute("disabled"));
        Assert.Contains("citus-button--loading", primary.GetAttribute("class"));
    }
}

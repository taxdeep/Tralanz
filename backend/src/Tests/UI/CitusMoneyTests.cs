using System.Globalization;
using Bunit;
using Citus.Ui.Shared.Business;

namespace Tests.UI;

/// <summary>
/// P1.1 defenses for the canonical money surface: <see cref="MoneyFormat"/>
/// (pure formatting rules) and <see cref="CitusMoney"/> (render contract).
/// </summary>
public sealed class CitusMoneyTests : BunitContext
{
    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(4, 2)]
    [InlineData(-1, 2)]
    public void MoneyFormat_Normalize_ClampsToSupportedPrecision(int input, int expected)
    {
        Assert.Equal(expected, MoneyFormat.Normalize(input));
    }

    [Theory]
    [InlineData(2, "0.00")]
    [InlineData(3, "0.000")]
    [InlineData(4, "0.00")]
    public void MoneyFormat_EditFormat_MatchesPrecision(int decimals, string expected)
    {
        Assert.Equal(expected, MoneyFormat.EditFormat(decimals));
    }

    [Fact]
    public void MoneyFormat_Amount_UsesThousandsSeparatorsAndCompanyPrecision()
    {
        using var _ = CultureScope.Invariant();

        Assert.Equal("1,234.50", MoneyFormat.Amount(1234.5m, 2));
        Assert.Equal("1,234.500", MoneyFormat.Amount(1234.5m, 3));
        Assert.Equal("-1,234.50", MoneyFormat.Amount(-1234.5m, 2));
        // Unsupported precision falls back to 2 rather than throwing.
        Assert.Equal("1,234.50", MoneyFormat.Amount(1234.5m, 9));
    }

    [Fact]
    public void CitusMoney_RendersFormattedValueWithCurrencyAndDefaultRightAlign()
    {
        using var _ = CultureScope.Invariant();

        var cut = Render<CitusMoney>(p => p
            .Add(x => x.Amount, 1234.5m)
            .Add(x => x.Currency, "usd")
            .Add(x => x.Decimals, 2));

        Assert.Equal("1,234.50", cut.Find(".citus-money__value").TextContent.Trim());
        Assert.Equal("USD", cut.Find(".citus-money__currency").TextContent.Trim());
        var root = cut.Find(".citus-money");
        Assert.Contains("text-align:right", root.GetAttribute("style"));
        Assert.DoesNotContain("citus-money--left", root.GetAttribute("class"));
        Assert.DoesNotContain("citus-money--emphasis", root.GetAttribute("class"));
    }

    [Fact]
    public void CitusMoney_EmphasisAndLeftAlignAreReflectedInMarkup()
    {
        using var _ = CultureScope.Invariant();

        var cut = Render<CitusMoney>(p => p
            .Add(x => x.Amount, 1000m)
            .Add(x => x.Decimals, 3)
            .Add(x => x.Emphasis, true)
            .Add(x => x.Align, CitusMoney.CitusMoneyAlign.Left)
            .Add(x => x.Class, "grand-total"));

        Assert.Equal("1,000.000", cut.Find(".citus-money__value").TextContent.Trim());
        Assert.Empty(cut.FindAll(".citus-money__currency"));
        var root = cut.Find(".citus-money");
        Assert.Contains("citus-money--emphasis", root.GetAttribute("class"));
        Assert.Contains("citus-money--left", root.GetAttribute("class"));
        Assert.Contains("grand-total", root.GetAttribute("class"));
        Assert.Null(root.GetAttribute("style"));
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previous;

        private CultureScope(CultureInfo previous) => _previous = previous;

        public static CultureScope Invariant()
        {
            var scope = new CultureScope(CultureInfo.CurrentCulture);
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            return scope;
        }

        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }
}

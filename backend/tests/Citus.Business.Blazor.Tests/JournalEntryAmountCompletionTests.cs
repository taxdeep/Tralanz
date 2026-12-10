using System.Collections;
using System.Globalization;
using System.Reflection;
using Citus.Business.Blazor.Components.Features.JournalEntry;
using Citus.Business.Blazor.Services;

namespace Citus.Business.Blazor.Tests;

public sealed class JournalEntryAmountCompletionTests
{
    private readonly JournalEntryCreatePage _page = new();

    public JournalEntryAmountCompletionTests()
    {
        for (var i = 0; i < 4; i++) Invoke("AddLine");
    }

    [Theory]
    [InlineData("UpdateCredit", "1.86", "1.86", "0")]
    [InlineData("UpdateDebit", "1.86", "0", "1.86")]
    [InlineData("UpdateDebit", "0.123", "0", "0.123")]
    public void SelectingAccount_CompletesOppositeSide(
        string update, string amount, string expectedDebit, string expectedCredit)
    {
        Invoke(update, 0, amount);

        PickAccount(1);

        AssertAmounts(1, decimal.Parse(expectedDebit, CultureInfo.InvariantCulture), decimal.Parse(expectedCredit, CultureInfo.InvariantCulture));
        AssertAmounts(2, 0m, 0m);
        AssertAmounts(3, 0m, 0m);
    }

    [Fact]
    public void SelectingAccount_UsesDifferenceAcrossAllLines()
    {
        Invoke("UpdateDebit", 0, "100");
        Invoke("UpdateCredit", 1, "25.10");
        Invoke("UpdateCredit", 2, "40.20");

        PickAccount(3);

        AssertAmounts(3, 0m, 34.70m);
        AssertAmounts(4, 0m, 0m); // The trailing row stays blank.
    }

    [Theory]
    [InlineData("UpdateDebit", "UpdateCredit")]
    [InlineData("UpdateCredit", "UpdateDebit")]
    public void SelectingOrReplacingAccount_PreservesExistingAmount(string first, string second)
    {
        Invoke(first, 0, "100");
        Invoke(second, 1, "25");

        PickAccount(1);
        PickAccount(1);

        AssertAmounts(1, second == "UpdateDebit" ? 25m : 0m, second == "UpdateCredit" ? 25m : 0m);
    }

    [Fact]
    public void BalancedOrEmptyEntry_DoesNotFillAnAmount()
    {
        PickAccount(0);
        AssertAmounts(0, 0m, 0m);
        Invoke("UpdateDebit", 0, "100");
        Invoke("UpdateCredit", 1, "100");

        PickAccount(2);

        AssertAmounts(2, 0m, 0m);
    }

    [Fact]
    public void CompletedAmount_CanBeOverriddenAndSplitAcrossLines()
    {
        Invoke("UpdateCredit", 0, "100");
        PickAccount(1);
        AssertAmounts(1, 100m, 0m);

        Invoke("UpdateDebit", 1, "60");
        PickAccount(2);

        AssertAmounts(1, 60m, 0m);
        AssertAmounts(2, 40m, 0m);
    }

    [Fact]
    public void EditingAnotherLine_DoesNotRecalculateCompletedAmount()
    {
        Invoke("UpdateCredit", 0, "100");
        PickAccount(1);

        Invoke("UpdateCredit", 0, "150");

        AssertAmounts(1, 100m, 0m);
    }

    [Fact]
    public void EditingOppositeSide_ClearsCompletedAmount()
    {
        Invoke("UpdateCredit", 0, "100");
        PickAccount(1);

        Invoke("UpdateCredit", 1, "25");

        AssertAmounts(1, 0m, 25m);
    }

    [Fact]
    public void ClearingAllLines_RemovesCompletedAmounts()
    {
        Invoke("UpdateCredit", 0, "1.86");
        PickAccount(1);

        Invoke("ClearAllLines");
        PickAccount(0);

        AssertAmounts(0, 0m, 0m);
    }

    private void PickAccount(int index) => Invoke("OnAccountPicked", index, new AccountSummary(
        Id: Guid.NewGuid(), CompanyId: CompanyId.FromOrdinal(1), EntityNumber: "49200",
        Code: "49200", Name: "INTEREST REVENUE", RootType: "revenue", DetailType: null,
        IsActive: true, IsSystem: false, IsSystemDefault: false, SystemKey: null,
        SystemRole: null, CurrencyCode: "CAD", AllowManualPosting: true,
        CreatedAt: DateTimeOffset.UnixEpoch, UpdatedAt: DateTimeOffset.UnixEpoch));

    // Exercise the page's actual event handlers without initializing HTTP or
    // posting a journal. The edit-state record is private to the Razor page.
    private void Invoke(string method, params object?[] args) =>
        typeof(JournalEntryCreatePage).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_page, args);

    private void AssertAmounts(int index, decimal debit, decimal credit)
    {
        var lines = (IList)typeof(JournalEntryCreatePage)
            .GetField("_lines", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_page)!;
        var line = lines[index]!;
        Assert.Equal(debit, (decimal)line.GetType().GetProperty("Debit")!.GetValue(line)!);
        Assert.Equal(credit, (decimal)line.GetType().GetProperty("Credit")!.GetValue(line)!);
    }
}

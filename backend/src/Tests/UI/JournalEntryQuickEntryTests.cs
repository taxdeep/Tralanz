using Citus.Business.Blazor.Services;
using SharedKernel.Identity;

namespace Tests.UI;

/// <summary>
/// P1.3 quick-entry pure-logic coverage: TSV parsing, exact account-code
/// mapping, hotkey reducer, template application and balance display.
/// No DOM, no clipboard API, no posting path involved.
/// </summary>
public sealed class JournalEntryQuickEntryTests
{
    [Fact]
    public void ParseTsv_ReadsFixedColumnOrder_AndSkipsSingleHeader()
    {
        var tsv = "Account Code\tDebit\tCredit\tDescription\r\n" +
                  "1000\t1,250.50\t\tCash receipt\r\n" +
                  "4000\t\t1250.50\tSales revenue\tQ4\n";

        var result = JournalEntryQuickEntryLogic.ParseTsv(tsv, moneyDecimals: 2);

        Assert.Equal(1, result.SkippedHeaderLines);
        Assert.Empty(result.Problems);
        Assert.Equal(2, result.Lines.Count);
        Assert.Equal("1000", result.Lines[0].AccountCode);
        Assert.Equal(1250.50m, result.Lines[0].Debit);
        Assert.Equal(0m, result.Lines[0].Credit);
        Assert.Equal("Cash receipt", result.Lines[0].Description);
        Assert.Equal("4000", result.Lines[1].AccountCode);
        Assert.Equal(0m, result.Lines[1].Debit);
        Assert.Equal(1250.50m, result.Lines[1].Credit);
        Assert.Equal("Sales revenue Q4", result.Lines[1].Description);
        Assert.Equal(3, result.Lines[1].SourceLine);
    }

    [Fact]
    public void ParseTsv_RejectsInvalidPrecisionNegativeBothSidedAndBlankAmounts()
    {
        var tsv = "1000\t10.123\t\tToo many decimals\n" +
                  "1010\t-5\t\tNegative\n" +
                  "1020\t10\t5\tBoth sides\n" +
                  "1030\t\t\tNo amount\n" +
                  "1040\t12.34\t\tValid\n";

        var result = JournalEntryQuickEntryLogic.ParseTsv(tsv, moneyDecimals: 2);

        Assert.Single(result.Lines);
        Assert.Equal("1040", result.Lines[0].AccountCode);
        Assert.Equal(4, result.Problems.Count);
        Assert.Contains(result.Problems, p => p.SourceLine == 1 && p.Message.Contains("decimal places"));
        Assert.Contains(result.Problems, p => p.SourceLine == 2 && p.Message.Contains("Invalid amount"));
        Assert.Contains(result.Problems, p => p.SourceLine == 3 && p.Message.Contains("both a debit and a credit"));
        Assert.Contains(result.Problems, p => p.SourceLine == 4 && p.Message.Contains("Enter a debit or credit"));
    }

    [Fact]
    public void ParseTsv_HonorsThreeDecimalPrecision_AndSingleColumnProblem()
    {
        var result = JournalEntryQuickEntryLogic.ParseTsv(
            "1000\t12.345\t\tThree decimals\n1040\n1050\tbad-row\n", 3);

        Assert.Single(result.Lines);
        Assert.Equal(12.345m, result.Lines[0].Debit);
        Assert.Equal(2, result.Problems.Count);
        Assert.Contains("tab-separated", result.Problems[0].Message);
        Assert.Contains("Invalid amount", result.Problems[1].Message);
    }

    [Fact]
    public void MapPasteRows_PreservesUnmatchedInactiveAndDisallowedRowsInOrder()
    {
        var accounts = JournalEntryQuickEntryLogic.IndexAccounts(new[]
        {
            Account("1000", "Cash"),
            Account("2000", "Inactive Bank", isActive: false),
            Account("3000", "Locked Expense", allowManual: false),
        });

        var parsed = JournalEntryQuickEntryLogic.ParseTsv(
            "1000\t10\t\tOK\n" +
            "9999\t5\t\tUnknown\n" +
            "2000\t\t3\tInactive\n" +
            "3000\t\t2\tDisallowed\n" +
            "1000\tnot-a-number\t\tBad amount\n", 2);

        var rows = JournalEntryQuickEntryLogic.MapPasteRows(parsed, accounts);

        Assert.Equal(5, rows.Count);
        Assert.False(rows[0].IsProblem);
        Assert.Equal("1000 Cash", rows[0].AccountDisplay);
        Assert.True(rows[1].IsProblem && rows[1].AccountCode == "9999" && rows[1].Debit == 5m);
        Assert.Contains("not found", rows[1].Problem);
        Assert.True(rows[2].IsProblem && rows[2].Credit == 3m);
        Assert.Contains("inactive", rows[2].Problem);
        Assert.True(rows[3].IsProblem && rows[3].Credit == 2m);
        Assert.Contains("manual posting", rows[3].Problem);
        Assert.True(rows[4].IsProblem && rows[4].RawDebit == "not-a-number");
        Assert.Contains("Invalid amount", rows[4].Problem);
    }

    [Theory]
    [InlineData("s", true, false, false, "save-draft")]
    [InlineData("S", true, false, false, "save-draft")]
    [InlineData("Enter", true, false, false, "post")]
    [InlineData("n", false, true, false, "add-line")]
    [InlineData("F2", false, false, false, "focus-find")]
    [InlineData("Escape", false, false, false, "close-overlay")]
    [InlineData("r", true, false, false, null)]
    [InlineData("s", false, false, false, null)]
    [InlineData("s", true, false, true, null)]
    [InlineData("n", false, true, true, null)]
    [InlineData("F5", false, false, false, null)]
    [InlineData("Escape", true, false, false, null)]
    public void ResolveHotkey_InterceptsOnlyRegisteredCombinations(
        string key, bool ctrlOrMeta, bool alt, bool shift, string? expected)
    {
        Assert.Equal(expected, JournalEntryQuickEntryLogic.ResolveHotkey(key, ctrlOrMeta, alt, shift));
    }

    [Fact]
    public void ApplyTemplate_UsesAccountIdTruth_AndLeavesBlankAmountsEmpty()
    {
        var accountId = Guid.NewGuid();
        var template = new[]
        {
            new JournalEntryTemplateLineDto(2, accountId, "4000", "Sales", "credit", "fixed", 250m, "Revenue", ""),
            new JournalEntryTemplateLineDto(1, accountId, "1000", "Cash", "debit", "blank", 999m, "Cash in", ""),
        };

        var lines = JournalEntryQuickEntryLogic.ApplyTemplate(template);

        Assert.Equal(2, lines.Count);
        Assert.Equal("1000", lines[0].AccountCode);
        Assert.Equal("1000 Cash", lines[0].AccountDisplay);
        Assert.Equal(0m, lines[0].Debit);
        Assert.Equal(0m, lines[0].Credit);
        Assert.Equal("4000", lines[1].AccountCode);
        Assert.Equal(0m, lines[1].Debit);
        Assert.Equal(250m, lines[1].Credit);
        Assert.False(JournalEntryQuickEntryLogic.CalcBalance(lines).IsBalanced);
    }

    [Fact]
    public void BuildTemplateLines_RoundTripsMeaningfulLines_AndOmitsEmptyRows()
    {
        var accountId = Guid.NewGuid();
        var original = new[]
        {
            new JournalLineEditState("1000", "1000 Cash", accountId, Debit: 75m, Description: "Cash"),
            new JournalLineEditState("4000", "4000 Sales", Guid.NewGuid(), Credit: 75m, Description: "Sales", NameDisplay: "Acme"),
            new JournalLineEditState(),
        };

        var templateLines = JournalEntryQuickEntryLogic.BuildTemplateLines(original);
        var applied = JournalEntryQuickEntryLogic.ApplyTemplate(templateLines);

        Assert.Equal(2, templateLines.Count);
        Assert.Equal("debit", templateLines[0].Direction);
        Assert.Equal("fixed", templateLines[0].AmountMode);
        Assert.Equal("credit", templateLines[1].Direction);
        Assert.Equal("Acme", templateLines[1].Memo);
        Assert.Equal(2, applied.Count);
        Assert.True(JournalEntryQuickEntryLogic.CalcBalance(applied).IsBalanced);
        Assert.Equal(0m, JournalEntryQuickEntryLogic.CalcBalance(applied).Difference);
    }

    [Fact]
    public void ApplyRepeatDraft_BuildsFreshUnbalancedAwareLines()
    {
        var draft = new JournalEntryRepeatDraftDto("JE-2026-0042", "USD", new[]
        {
            new JournalEntryRepeatLineDto(Guid.NewGuid(), "1000", "Cash", "Memo", 50m, 0m),
            new JournalEntryRepeatLineDto(Guid.NewGuid(), "4000", "Sales", "Memo", 0m, 50m),
        });

        var lines = JournalEntryQuickEntryLogic.ApplyRepeatDraft(draft);

        Assert.Equal(2, lines.Count);
        Assert.Equal("1000 Cash", lines[0].AccountDisplay);
        Assert.Equal(50m, lines[0].Debit);
        Assert.True(JournalEntryQuickEntryLogic.CalcBalance(lines).IsBalanced);
    }

    private static AccountSummary Account(string code, string name, bool isActive = true, bool allowManual = true) =>
        new(
            Guid.NewGuid(),
            CompanyId.FromOrdinal(1),
            $"ACC-{code}",
            code,
            name,
            "asset",
            null,
            isActive,
            false,
            false,
            null,
            null,
            "USD",
            allowManual,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch);
}

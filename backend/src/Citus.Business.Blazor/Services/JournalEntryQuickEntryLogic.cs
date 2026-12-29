using System.Globalization;
using Citus.Ui.Shared.Business;

namespace Citus.Business.Blazor.Services;

/// <summary>
/// UI-side line state shared by the journal entry form and its quick-entry
/// pure logic (templates, repeat last, TSV paste, balance display).
/// </summary>
public sealed record JournalLineEditState(
    string AccountCode = "",
    string AccountDisplay = "",
    Guid? AccountId = null,
    string NameDisplay = "",
    Guid? NameEntityId = null,
    string NameEntityType = "",
    string Description = "",
    decimal Debit = 0m,
    decimal Credit = 0m,
    Guid? TaxCodeSetId = null);

public sealed record JournalLineBalance(
    decimal Debit,
    decimal Credit,
    decimal Difference,
    bool IsBalanced);

public sealed record ParsedPasteLine(
    int SourceLine,
    string AccountCode,
    decimal Debit,
    decimal Credit,
    string Description,
    string RawDebit,
    string RawCredit);

public sealed record PasteProblem(
    int SourceLine,
    string AccountCode,
    string RawDebit,
    string RawCredit,
    string Description,
    string Message);

public sealed record PasteParseResult(
    IReadOnlyList<ParsedPasteLine> Lines,
    IReadOnlyList<PasteProblem> Problems,
    int SkippedHeaderLines);

public sealed record MappedPasteRow(
    int SourceLine,
    string AccountCode,
    Guid? AccountId,
    string AccountDisplay,
    decimal Debit,
    decimal Credit,
    string Description,
    string RawDebit,
    string RawCredit,
    bool IsProblem,
    string? Problem);

/// <summary>
/// Pure, side-effect-free logic for P1.3 quick entry. No clipboard API, no
/// DOM access, no posting logic — safe to cover exhaustively in unit tests.
/// </summary>
public static class JournalEntryQuickEntryLogic
{
    public static JournalLineBalance CalcBalance(IEnumerable<JournalLineEditState> lines)
    {
        var debit = lines.Sum(static l => l.Debit);
        var credit = lines.Sum(static l => l.Credit);
        return new JournalLineBalance(
            debit,
            credit,
            Math.Abs(debit - credit),
            debit > 0m && debit == credit);
    }

    public static bool IsLineEmpty(JournalLineEditState line) =>
        string.IsNullOrWhiteSpace(line.AccountCode) &&
        string.IsNullOrWhiteSpace(line.Description) &&
        line.Debit == 0m &&
        line.Credit == 0m &&
        line.NameEntityId is null &&
        line.TaxCodeSetId is null;

    public static string FormatDecimalForInput(decimal amount) =>
        amount == 0m ? string.Empty : amount.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parse an amount honoring the company's configured decimal precision.
    /// Blank is accepted as zero; negative values and excess fractional
    /// precision are rejected rather than silently rounded.
    /// </summary>
    public static bool TryParseAmount(
        string? raw,
        int moneyDecimals,
        out decimal amount,
        out string? error)
    {
        amount = 0m;
        error = null;
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return true;
        }

        var cleaned = text.Replace(" ", string.Empty).Replace(",", string.Empty);
        if (!decimal.TryParse(cleaned, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            || parsed < 0m
            || parsed > 999_999_999_999m)
        {
            error = $"Invalid amount '{text}'.";
            return false;
        }

        var scale = MoneyFormat.Normalize(moneyDecimals);
        var factor = scale == 3 ? 1000m : 100m;
        if (parsed * factor != decimal.Truncate(parsed * factor))
        {
            error = $"Amount '{text}' exceeds the company's {scale} decimal places.";
            return false;
        }

        amount = Math.Round(parsed, scale, MidpointRounding.AwayFromZero);
        return true;
    }

    /// <summary>
    /// Parse Excel/TSV clipboard text with fixed column order:
    /// Account Code | Debit | Credit | Description.
    /// A single header line is ignored when detected. Every nonblank row is
    /// either parsed or reported as a problem — nothing is silently dropped.
    /// </summary>
    public static PasteParseResult ParseTsv(string? text, int moneyDecimals = 2)
    {
        var lines = new List<ParsedPasteLine>();
        var problems = new List<PasteProblem>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return new PasteParseResult(lines, problems, 0);
        }

        var rawLines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var skippedHeader = 0;
        var firstNonBlankSeen = false;

        for (var i = 0; i < rawLines.Length; i++)
        {
            var raw = rawLines[i];
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var sourceLine = i + 1;
            var columns = raw.Split('\t');
            var accountCode = columns.Length > 0 ? columns[0].Trim() : string.Empty;
            var rawDebit = columns.Length > 1 ? columns[1].Trim() : string.Empty;
            var rawCredit = columns.Length > 2 ? columns[2].Trim() : string.Empty;
            var description = columns.Length > 3
                ? string.Join(" ", columns.Skip(3).Select(static c => c.Trim()).Where(static c => c.Length > 0))
                : string.Empty;

            if (!firstNonBlankSeen)
            {
                firstNonBlankSeen = true;
                if (IsHeaderRow(accountCode, rawDebit, rawCredit, description))
                {
                    skippedHeader++;
                    continue;
                }
            }

            if (columns.Length < 2)
            {
                problems.Add(new PasteProblem(sourceLine, accountCode, rawDebit, rawCredit, description,
                    "Expected tab-separated columns: Account Code / Debit / Credit / Description."));
                continue;
            }

            if (accountCode.Length == 0)
            {
                problems.Add(new PasteProblem(sourceLine, accountCode, rawDebit, rawCredit, description,
                    "Missing account code."));
                continue;
            }

            var problemMessages = new List<string>();
            var debitOk = TryParseAmount(rawDebit, moneyDecimals, out var debit, out var debitError);
            var creditOk = TryParseAmount(rawCredit, moneyDecimals, out var credit, out var creditError);
            if (!debitOk) problemMessages.Add(debitError!);
            if (!creditOk) problemMessages.Add(creditError!);
            if (debitOk && creditOk)
            {
                if (debit > 0m && credit > 0m)
                {
                    problemMessages.Add("A line cannot have both a debit and a credit.");
                }
                else if (debit == 0m && credit == 0m)
                {
                    problemMessages.Add("Enter a debit or credit amount.");
                }
            }

            if (problemMessages.Count > 0)
            {
                problems.Add(new PasteProblem(sourceLine, accountCode, rawDebit, rawCredit, description,
                    string.Join(" ", problemMessages)));
                continue;
            }

            lines.Add(new ParsedPasteLine(sourceLine, accountCode, debit, credit, description, rawDebit, rawCredit));
        }

        return new PasteParseResult(lines, problems, skippedHeader);
    }

    public static IReadOnlyDictionary<string, AccountSummary> IndexAccounts(
        IEnumerable<AccountSummary> accounts) =>
        accounts.Where(static a => !string.IsNullOrWhiteSpace(a.Code))
            .GroupBy(static a => a.Code, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);

    /// <summary>
    /// Maps parsed rows against the company's accounts by exact code.
    /// Unmatched, inactive, manual-posting-disabled, and invalid rows are all
    /// preserved in source order with a problem message for row highlighting.
    /// </summary>
    public static IReadOnlyList<MappedPasteRow> MapPasteRows(
        PasteParseResult parsed,
        IReadOnlyDictionary<string, AccountSummary> accountsByCode)
    {
        var rows = new List<MappedPasteRow>(parsed.Lines.Count + parsed.Problems.Count);

        foreach (var line in parsed.Lines)
        {
            if (!accountsByCode.TryGetValue(line.AccountCode, out var account))
            {
                rows.Add(new MappedPasteRow(line.SourceLine, line.AccountCode, null, line.AccountCode,
                    line.Debit, line.Credit, line.Description, line.RawDebit, line.RawCredit,
                    true, $"Line {line.SourceLine}: account '{line.AccountCode}' was not found."));
                continue;
            }

            if (!account.IsActive)
            {
                rows.Add(new MappedPasteRow(line.SourceLine, line.AccountCode, null, line.AccountCode,
                    line.Debit, line.Credit, line.Description, line.RawDebit, line.RawCredit,
                    true, $"Line {line.SourceLine}: account '{line.AccountCode}' is inactive."));
                continue;
            }

            if (!account.AllowManualPosting)
            {
                rows.Add(new MappedPasteRow(line.SourceLine, line.AccountCode, null, line.AccountCode,
                    line.Debit, line.Credit, line.Description, line.RawDebit, line.RawCredit,
                    true, $"Line {line.SourceLine}: account '{line.AccountCode}' does not allow manual posting."));
                continue;
            }

            rows.Add(new MappedPasteRow(line.SourceLine, account.Code, account.Id,
                $"{account.Code} {account.Name}", line.Debit, line.Credit, line.Description,
                line.RawDebit, line.RawCredit, false, null));
        }

        foreach (var problem in parsed.Problems)
        {
            rows.Add(new MappedPasteRow(problem.SourceLine, problem.AccountCode, null,
                problem.AccountCode, 0m, 0m, problem.Description, problem.RawDebit, problem.RawCredit,
                true, $"Line {problem.SourceLine}: {problem.Message}"));
        }

        return rows.OrderBy(static r => r.SourceLine).ToArray();
    }

    /// <summary>
    /// Single keyboard-reducer source of truth mirrored by citus-hotkeys.js.
    /// Unregistered combinations return null so native editing and browser
    /// shortcuts are never intercepted.
    /// </summary>
    public static string? ResolveHotkey(string? key, bool ctrlOrMeta, bool alt, bool shift = false)
    {
        if (ctrlOrMeta && !alt && !shift)
        {
            return key switch
            {
                "s" or "S" => "save-draft",
                "Enter" => "post",
                _ => null,
            };
        }

        if (alt && !ctrlOrMeta && !shift && (key == "n" || key == "N"))
        {
            return "add-line";
        }

        if (!ctrlOrMeta && !alt && !shift)
        {
            return key switch
            {
                "F2" => "focus-find",
                "Escape" => "close-overlay",
                _ => null,
            };
        }

        return null;
    }

    /// <summary>
    /// Apply a saved template to a fresh draft. Blank amount modes stay empty;
    /// nothing is auto-balanced or posted.
    /// </summary>
    public static IReadOnlyList<JournalLineEditState> ApplyTemplate(
        IReadOnlyList<JournalEntryTemplateLineDto> templateLines)
    {
        var result = new List<JournalLineEditState>(templateLines.Count);
        foreach (var line in templateLines.OrderBy(static l => l.LineNumber))
        {
            var isFixed = string.Equals(line.AmountMode, "fixed", StringComparison.OrdinalIgnoreCase) && line.Amount > 0m;
            var isDebit = string.Equals(line.Direction, "debit", StringComparison.OrdinalIgnoreCase);
            result.Add(new JournalLineEditState(
                AccountCode: line.AccountCode,
                AccountDisplay: string.IsNullOrWhiteSpace(line.AccountName)
                    ? line.AccountCode
                    : $"{line.AccountCode} {line.AccountName}",
                AccountId: line.AccountId == Guid.Empty ? null : line.AccountId,
                Description: line.Description,
                Debit: isFixed && isDebit ? line.Amount : 0m,
                Credit: isFixed && !isDebit ? line.Amount : 0m,
                NameDisplay: line.Memo));
        }

        return result;
    }

    public static IReadOnlyList<JournalLineEditState> ApplyRepeatDraft(
        JournalEntryRepeatDraftDto draft)
    {
        var result = new List<JournalLineEditState>(draft.Lines.Count);
        foreach (var line in draft.Lines)
        {
            result.Add(new JournalLineEditState(
                AccountCode: line.AccountCode,
                AccountDisplay: string.IsNullOrWhiteSpace(line.AccountName)
                    ? line.AccountCode
                    : $"{line.AccountCode} {line.AccountName}",
                AccountId: line.AccountId == Guid.Empty ? null : line.AccountId,
                Description: line.Description,
                Debit: line.Debit,
                Credit: line.Credit));
        }

        return result;
    }

    public static IReadOnlyList<JournalEntryTemplateLineDto> BuildTemplateLines(
        IEnumerable<JournalLineEditState> lines)
    {
        var meaningful = lines.Where(static l => !IsLineEmpty(l)).ToArray();
        var result = new List<JournalEntryTemplateLineDto>(meaningful.Length);
        for (var i = 0; i < meaningful.Length; i++)
        {
            var line = meaningful[i];
            var amount = line.Debit > 0m ? line.Debit : line.Credit;
            result.Add(new JournalEntryTemplateLineDto(
                LineNumber: i + 1,
                AccountId: line.AccountId ?? Guid.Empty,
                AccountCode: line.AccountCode.Trim(),
                AccountName: ExtractAccountName(line.AccountDisplay, line.AccountCode),
                Direction: line.Credit > 0m && line.Debit == 0m ? "credit" : "debit",
                AmountMode: amount > 0m ? "fixed" : "blank",
                Amount: amount,
                Description: line.Description,
                Memo: line.NameDisplay));
        }

        return result;
    }

    private static string ExtractAccountName(string display, string code)
    {
        if (string.IsNullOrWhiteSpace(display)) return string.Empty;
        return display.StartsWith(code + " ", StringComparison.Ordinal)
            ? display[(code.Length + 1)..].Trim()
            : display.Trim();
    }

    private static bool IsHeaderRow(string accountCode, string debit, string credit, string description)
    {
        var first = accountCode.Trim().ToLowerInvariant();
        var rest = $"{debit} {credit} {description}".ToLowerInvariant();
        if (first is not ("account" or "account code" or "code" or "科目" or "科目编码"))
        {
            return false;
        }
        return rest.Contains("debit") || rest.Contains("credit") || rest.Contains("借") || rest.Contains("贷");
    }
}

namespace Citus.Accounting.Application.Repositories;

/// <summary>
/// Read-only snapshot of the company's most recent posted manual journal,
/// used by the "Repeat last" quick-entry action to build a fresh draft.
/// Counterparty / tax selections are intentionally not carried forward so
/// what the operator sees on the draft is exactly what will be posted.
/// </summary>
public sealed record JournalEntryRepeatDraft(
    string DisplayNumber,
    string TransactionCurrencyCode,
    IReadOnlyList<JournalEntryRepeatLine> Lines);

public sealed record JournalEntryRepeatLine(
    Guid AccountId,
    string AccountCode,
    string AccountName,
    string Description,
    decimal Debit,
    decimal Credit);

using Citus.Accounting.Api.Endpoints.Support;

namespace Citus.Accounting.Api.Tests;

/// <summary>
/// The journal list's Type column: fixed labels for known types, readable
/// words for the rest, and imported entries marked as imported.
/// </summary>
public sealed class JournalEntrySourceTypeLabelTests
{
    [Theory]
    [InlineData("manual_journal", "Manual Journal")]
    [InlineData("manual_journal_void", "Manual Journal Void")]
    [InlineData("bank_transfer", "Bank Transfer")]
    [InlineData("quickbooks_bill_payment_cheque", "Bill Payment Cheque (imported)")]
    [InlineData("wave_journal", "Journal (imported)")]
    [InlineData("", "Source Document")]
    public void LabelsReadAsWords(string sourceType, string expected) =>
        Assert.Equal(expected, ReviewMappers.MapJournalEntrySourceTypeLabel(sourceType));
}

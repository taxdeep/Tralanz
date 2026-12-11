namespace Citus.Accounting.Application.Reports;

/// <summary>
/// A sectioned report layout shared by the CSV / Excel / PDF exporters so
/// every export format renders the same accounting shape (title, sections,
/// rows, subtotals) without each exporter re-deriving the structure.
/// Lives in the Application layer (not Ui.Shared) because the PDF renderer
/// contract and the Infrastructure QuestPDF implementation both consume it,
/// and it carries no UI-specific dependency.
/// </summary>
public sealed record class ReportExportLayout
{
    public string ReportTitle { get; init; } = string.Empty;

    public string? Subtitle { get; init; }

    public string CompanyName { get; init; } = string.Empty;

    public string BaseCurrencyCode { get; init; } = string.Empty;

    public IReadOnlyList<ReportExportSection> Sections { get; init; } = Array.Empty<ReportExportSection>();

    public sealed record class ReportExportSection(
        string Title,
        decimal? SectionTotal,
        IReadOnlyList<ReportExportRow> Rows)
    {
        public bool IsTotal => Rows.Count == 0;
    }

    public sealed record class ReportExportRow(
        string? Code,
        string Label,
        decimal Amount,
        int Depth = 0,
        bool IsBold = false,
        bool IsTotal = false);
}

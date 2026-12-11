namespace Citus.Accounting.Application.Reports;

/// <summary>
/// Renders a normalized <see cref="ReportExportLayout"/> to PDF bytes. This is
/// the generic report PDF path used by the on-screen "Export to PDF" action
/// (as opposed to the letterhead-branded customer/vendor statement renderer).
/// </summary>
public interface IReportPdfRenderer
{
    byte[] Render(ReportExportLayout layout);
}

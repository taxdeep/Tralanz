using SharedKernel.Identity;

namespace Citus.Accounting.Application.Companies;

/// <summary>
/// Reads and writes the per-company date display format
/// (<c>companies.date_format</c>). The UI read path flows through the
/// session-summary projection; the write surface is the settings endpoint.
/// Supported values are "yyyymmdd" (default) and "mmddyyyy".
/// </summary>
public interface ICompanyDateFormatStore
{
    Task SetAsync(CompanyId companyId, string dateFormat, CancellationToken cancellationToken);

    /// <summary>Returns the company's date format; falls back to "yyyymmdd".</summary>
    Task<string> GetAsync(CompanyId companyId, CancellationToken cancellationToken);
}

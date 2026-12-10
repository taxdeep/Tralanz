namespace Citus.Accounting.Api;

/// <summary>
/// Body for PUT /accounting/company/settings/date-format. Self-contained DTO
/// (the SysAdmin → Business projects don't cross-reference DTOs). Allowed
/// values are "yyyymmdd" or "mmddyyyy"; the endpoint and store both validate.
/// </summary>
public sealed record CompanyDateFormatHttpRequest(string DateFormat);

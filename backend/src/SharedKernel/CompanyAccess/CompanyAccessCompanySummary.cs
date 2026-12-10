using SharedKernel.Identity;

namespace SharedKernel.CompanyAccess;

public sealed record class CompanyAccessCompanySummary
{
    public CompanyId Id { get; init; }

    public string CompanyCode { get; init; } = string.Empty;

    public string CompanyName { get; init; } = string.Empty;

    public string BaseCurrencyCode { get; init; } = string.Empty;

    public bool MultiCurrencyEnabled { get; init; }

    /// <summary>
    /// Drives the Items page Stock-kind gate, the Receipt / Shipment /
    /// Adjustment workbench visibility, and any other UI affordance
    /// that should only appear when the company has paid for the
    /// Inventory add-on. Defaults to <c>false</c>; flipped on by the
    /// activation wizard.
    /// </summary>
    public bool InventoryModuleEnabled { get; init; }

    public string Status { get; init; } = "active";

    public bool IsReadOnly { get; init; }

    /// <summary>
    /// Per-company money decimal places (2 default, or 3). Sourced from
    /// <c>companies.money_decimals</c> and surfaced to the Blazor shell so the
    /// central money formatter can render the configured precision.
    /// </summary>
    public int MoneyDecimals { get; init; } = 2;

    /// <summary>
    /// Per-company date display format ("yyyymmdd" default, or "mmddyyyy").
    /// Sourced from <c>companies.date_format</c> and surfaced to the Blazor
    /// shell so the central date formatter can render the configured format.
    /// </summary>
    public string DateFormat { get; init; } = "yyyymmdd";
}

namespace Citus.Ui.Shared.Business;

/// <summary>
/// UI-layer currency row for <see cref="CitusCurrencyPicker"/>. Deliberately
/// decoupled from any domain DTO so the shared UI library stays independent
/// of the business app's data contracts. Callers map their domain currency
/// type to this at the callsite.
/// </summary>
public sealed record CurrencyOption(
    string CurrencyCode,
    string CurrencyName,
    bool IsBaseCurrency,
    bool IsEnabled = true);

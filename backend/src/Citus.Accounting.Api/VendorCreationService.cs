using Citus.Accounting.Application.Abstractions;
using Citus.Modules.UnitySearch.Application.Contracts;
using Modules.Company.MultiCurrency;
using Npgsql;
using SharedKernel.Identity;

namespace Citus.Accounting.Api;

public enum VendorCreateStatus
{
    Ok,
    Invalid,
    Conflict,
    CurrencyUnavailable,
}

public sealed record VendorCreateOutcome(VendorCreateStatus Status, VendorRecord? Vendor, string? Message);

/// <summary>
/// Shared vendor-creation path (P2.5) used by both the signed-session
/// <c>POST /accounting/vendors</c> endpoint and the staged CSV import kind.
/// Mirrors <see cref="CustomerCreationService"/>: validation, currency
/// control account provisioning, persistence and search invalidation so the
/// UI and import surfaces cannot drift.
/// </summary>
public sealed class VendorCreationService(
    IVendorStore store,
    ICompanyCurrencyGovernanceWorkflow currencyWorkflow,
    IUnitySearchProjectionStore unitySearchProjectionStore)
{
    /// <summary>Maps the shared HTTP contract into the store request.</summary>
    public static VendorUpsertRequest ToUpsertRequest(VendorUpsertHttpRequest request) => new(
        DisplayName: request.DisplayName,
        DefaultCurrencyCode: request.DefaultCurrencyCode,
        Email: request.Email,
        Phone: request.Phone,
        AddressLine: request.AddressLine,
        City: request.City,
        ProvinceState: request.ProvinceState,
        PostalCode: request.PostalCode,
        Country: request.Country,
        TaxId: request.TaxId,
        Notes: request.Notes,
        PaymentTermId: request.PaymentTermId);

    public async Task<VendorCreateOutcome> CreateAsync(
        CompanyId companyId,
        UserId userId,
        VendorUpsertRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return new VendorCreateOutcome(VendorCreateStatus.Invalid, null, "Display name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.DefaultCurrencyCode))
        {
            return new VendorCreateOutcome(VendorCreateStatus.Invalid, null, "Default currency code is required.");
        }

        try
        {
            // Mirror of customer creation: provision per-currency AP control
            // accounts the moment a vendor is recorded in a foreign currency.
            await currencyWorkflow.EnableCurrencyAsync(
                companyId,
                request.DefaultCurrencyCode,
                userId,
                cancellationToken);

            var saved = await store.CreateAsync(companyId, request, cancellationToken);

            // Drop the unity-search projection timestamp so the new vendor
            // surfaces in pickers immediately.
            await unitySearchProjectionStore.InvalidateAsync(companyId, cancellationToken);
            return new VendorCreateOutcome(VendorCreateStatus.Ok, saved, null);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return new VendorCreateOutcome(
                VendorCreateStatus.Conflict,
                null,
                "Could not allocate a unique entity number. Please try saving again.");
        }
        catch (PostgresException ex) when (ex.SqlState == "23503")
        {
            return new VendorCreateOutcome(
                VendorCreateStatus.CurrencyUnavailable,
                null,
                $"Currency '{request.DefaultCurrencyCode}' is not available in this company. Enable it in Settings → Multi-currency.");
        }
    }
}

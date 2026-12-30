using Citus.Accounting.Application.Abstractions;
using Citus.Modules.UnitySearch.Application.Contracts;
using Modules.Company.MultiCurrency;
using Npgsql;
using SharedKernel.Identity;

namespace Citus.Accounting.Api;

public enum CustomerCreateStatus
{
    Ok,
    Invalid,
    Conflict,
    CurrencyUnavailable,
}

public sealed record CustomerCreateOutcome(CustomerCreateStatus Status, CustomerRecord? Customer, string? Message);

/// <summary>
/// Shared customer-creation path (P2.3) used by both the signed-session
/// <c>POST /accounting/customers</c> endpoint and the API-key
/// <c>POST /api/v1/customers</c> endpoint. Owns validation, currency control
/// account provisioning, persistence, search projection invalidation and the
/// <c>customer.created</c> audit row so the two surfaces cannot drift.
/// </summary>
public sealed class CustomerCreationService(
    ICustomerStore store,
    ICompanyCurrencyGovernanceWorkflow currencyWorkflow,
    IUnitySearchProjectionStore unitySearchProjectionStore,
    ICustomerAuditWriter auditWriter)
{
    /// <summary>Maps the shared HTTP contract into the store request.</summary>
    public static CustomerUpsertRequest ToUpsertRequest(CustomerUpsertHttpRequest request) => new(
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

    public async Task<CustomerCreateOutcome> CreateAsync(
        CompanyId companyId,
        CustomerAuditActor actor,
        CustomerUpsertRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);

        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return new CustomerCreateOutcome(CustomerCreateStatus.Invalid, null, "Display name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.DefaultCurrencyCode))
        {
            return new CustomerCreateOutcome(CustomerCreateStatus.Invalid, null, "Default currency code is required.");
        }

        try
        {
            // Picking a foreign currency for a counterparty is the operator's
            // commitment to do business in that currency, so make sure the
            // per-currency AR/AP control accounts are provisioned before the row
            // goes in. EnableCurrencyAsync is idempotent.
            var userForCurrency = string.IsNullOrWhiteSpace(actor.UserId)
                ? default
                : UserId.Parse(actor.UserId);
            await currencyWorkflow.EnableCurrencyAsync(
                companyId,
                request.DefaultCurrencyCode,
                userForCurrency,
                cancellationToken);

            var saved = await store.CreateAsync(companyId, request, cancellationToken);

            // Invalidate the unity-search projection so the new customer shows
            // up in pickers immediately.
            await unitySearchProjectionStore.InvalidateAsync(companyId, cancellationToken);

            await auditWriter.WriteCreatedAsync(companyId, actor, saved, cancellationToken);
            return new CustomerCreateOutcome(CustomerCreateStatus.Ok, saved, null);
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return new CustomerCreateOutcome(
                CustomerCreateStatus.Conflict,
                null,
                "Could not allocate a unique entity number. Please try saving again.");
        }
        catch (PostgresException ex) when (ex.SqlState == "23503")
        {
            return new CustomerCreateOutcome(
                CustomerCreateStatus.CurrencyUnavailable,
                null,
                $"Currency '{request.DefaultCurrencyCode}' is not available in this company. Enable it in Settings → Multi-currency.");
        }
    }
}

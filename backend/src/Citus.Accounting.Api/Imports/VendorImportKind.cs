using Citus.Accounting.Application.Abstractions;
using Citus.Platform.Core.Imports;
using SharedKernel.Identity;

namespace Citus.Accounting.Api.Imports;

/// <summary>
/// P2.5 <c>vendors</c> import kind: mirror of <see cref="CustomerImportKind"/>
/// on the AP side, committed through the shared
/// <see cref="VendorCreationService"/> (numbering, currency provisioning and
/// unity-search invalidation).
/// </summary>
public sealed class VendorImportKind(
    VendorCreationService vendorCreation,
    IVendorStore vendorStore) : IImportKind
{
    public const string KindValue = "vendors";

    private static readonly IReadOnlyList<ImportField> FieldList =
    [
        new("displayName", "Display name", Required: true, MaxLength: 200),
        new("defaultCurrencyCode", "Default currency code", Required: true, MaxLength: 3, Format: ImportFieldFormats.Currency),
        new("email", "Email", Required: false, MaxLength: 254, Format: ImportFieldFormats.Email),
        new("phone", "Phone", Required: false, MaxLength: 50),
        new("addressLine", "Address line", Required: false, MaxLength: 200),
        new("city", "City", Required: false, MaxLength: 100),
        new("provinceState", "Province / state", Required: false, MaxLength: 100),
        new("postalCode", "Postal code", Required: false, MaxLength: 20),
        new("country", "Country", Required: false, MaxLength: 100),
        new("taxId", "Tax ID", Required: false, MaxLength: 50),
        new("notes", "Notes", Required: false, MaxLength: 1000),
    ];

    public string Kind => KindValue;

    public string DisplayName => "Vendors";

    public string EntityLabel => "Vendor";

    public IReadOnlyList<ImportField> Fields => FieldList;

    public IReadOnlyList<string> BusinessKeyFields { get; } = ["displayName"];

    public async Task<IReadOnlyCollection<string>> ListExistingBusinessKeysAsync(
        string companyId,
        CancellationToken cancellationToken)
    {
        var vendors = await vendorStore.ListAsync(
            CompanyId.Parse(companyId),
            includeInactive: true,
            cancellationToken);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vendor in vendors)
        {
            var canonical = ImportFieldRules.CanonicalText(vendor.DisplayName);
            if (canonical is not null)
            {
                keys.Add(canonical);
            }
        }

        return keys;
    }

    public Task<ImportRowValidation> ValidateAsync(
        ImportRowContext context,
        CancellationToken cancellationToken) =>
        Task.FromResult(ImportFieldRules.ValidateAndNormalize(FieldList, context.Values));

    public async Task<ImportRowOutcome> CommitAsync(
        ImportRowContext context,
        CancellationToken cancellationToken)
    {
        var request = new VendorUpsertRequest(
            DisplayName: Value(context, "displayName"),
            DefaultCurrencyCode: Value(context, "defaultCurrencyCode"),
            Email: Optional(context, "email"),
            Phone: Optional(context, "phone"),
            AddressLine: Optional(context, "addressLine"),
            City: Optional(context, "city"),
            ProvinceState: Optional(context, "provinceState"),
            PostalCode: Optional(context, "postalCode"),
            Country: Optional(context, "country"),
            TaxId: Optional(context, "taxId"),
            Notes: Optional(context, "notes"),
            PaymentTermId: null);

        var user = string.IsNullOrWhiteSpace(context.ActorUserId)
            ? default
            : UserId.Parse(context.ActorUserId.Trim());

        var outcome = await vendorCreation.CreateAsync(
            CompanyId.Parse(context.CompanyId),
            user,
            request,
            cancellationToken);

        return outcome.Status == VendorCreateStatus.Ok && outcome.Vendor is not null
            ? ImportRowOutcome.Ok(outcome.Vendor.Id.ToString("D"))
            : ImportRowOutcome.Failed(outcome.Message ?? "Vendor could not be created.");
    }

    private static string Value(ImportRowContext context, string key) =>
        context.Values.TryGetValue(key, out var value) ? value ?? string.Empty : string.Empty;

    private static string? Optional(ImportRowContext context, string key)
    {
        var value = Value(context, key).Trim();
        return value.Length == 0 ? null : value;
    }
}

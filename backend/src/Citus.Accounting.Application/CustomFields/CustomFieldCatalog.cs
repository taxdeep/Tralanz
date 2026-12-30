using Citus.Platform.Core.BuiltIn;
using Modules.CompanyAccess.Memberships;

namespace Citus.Accounting.Application.CustomFields;

/// <summary>
/// P2.1: value types a custom field definition may declare. Mirrors the
/// <c>custom_field_definitions_type_chk</c> database check constraint.
/// </summary>
public static class CustomFieldTypeNames
{
    public const string Text = "text";
    public const string Textarea = "textarea";
    public const string Number = "number";
    public const string Decimal = "decimal";
    public const string Date = "date";
    public const string Boolean = "boolean";
    public const string Select = "select";

    public static IReadOnlyList<string> All { get; } = [Text, Textarea, Number, Decimal, Date, Boolean, Select];

    public static bool IsKnown(string? value) =>
        value is not null && All.Contains(value, StringComparer.Ordinal);
}

/// <summary>
/// P2.1: the explicit entity whitelist for custom fields.
///
/// Only master-data counterparties are extendable in the first batch. Every
/// accounting-truth / identity entity is permanently forbidden: a custom
/// field must never become a parallel ledger or a shadow identity record.
/// Reserved field keys are derived from the platform entity metadata plus the
/// entity's own storage columns so a custom field can never shadow a core
/// column.
/// </summary>
public static class CustomFieldEntityCatalog
{
    public const string Customers = "customers";
    public const string Vendors = "vendors";

    public static IReadOnlyList<string> ExtendableEntities { get; } = [Customers, Vendors];

    public static IReadOnlyList<string> ForbiddenEntities { get; } =
    [
        "journal_entries",
        "journal_entry_lines",
        "ledger_entries",
        "ar_open_items",
        "ap_open_items",
        "fx_revaluation_batches",
        "accounts",
        "tax_codes",
        "companies",
        "users",
        "company_memberships",
        "business_sessions",
        "platform_modules",
        "platform_entities",
    ];

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> EntityColumns =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [Customers] =
            [
                "id", "company_id", "entity_number", "customer_number", "display_name",
                "default_currency_code", "email", "phone", "address_line", "city",
                "province_state", "postal_code", "country", "tax_id", "notes",
                "payment_term_id", "is_active", "created_at", "updated_at",
            ],
            [Vendors] =
            [
                "id", "company_id", "entity_number", "vendor_number", "display_name",
                "default_currency_code", "email", "phone", "address_line", "city",
                "province_state", "postal_code", "country", "tax_id", "notes",
                "payment_term_id", "is_active", "created_at", "updated_at",
            ],
        };

    public static bool IsExtendable(string? entityName) =>
        entityName is not null && ExtendableEntities.Contains(entityName, StringComparer.Ordinal);

    public static bool IsForbidden(string? entityName) =>
        entityName is not null && ForbiddenEntities.Contains(entityName, StringComparer.Ordinal);

    /// <summary>
    /// Keys a custom field on <paramref name="entityName"/> must not use:
    /// the built-in entity metadata field names plus the real storage columns
    /// of the whitelisted entity.
    /// </summary>
    public static IReadOnlySet<string> ReservedFieldKeys(string entityName)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { "id", "company_id" };
        foreach (var entity in CitusPlatformKernel.GetBuiltInEntities())
        {
            if (!string.Equals(entity.Name, entityName, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var field in entity.Fields)
            {
                keys.Add(field.Name);
            }
        }

        if (EntityColumns.TryGetValue(entityName, out var columns))
        {
            foreach (var column in columns)
            {
                keys.Add(column);
            }
        }

        return keys;
    }

    /// <summary>
    /// Entity-level read token inherited when a definition leaves
    /// <c>read_permission</c> empty.
    /// </summary>
    public static string? EntityReadPermission(string entityName) => entityName switch
    {
        Customers => CompanyMembershipPermissionCatalog.ArCustomerView,
        Vendors => CompanyMembershipPermissionCatalog.ApVendorView,
        _ => null,
    };

    /// <summary>
    /// Entity-level write token inherited when a definition leaves
    /// <c>write_permission</c> empty.
    /// </summary>
    public static string? EntityWritePermission(string entityName) => entityName switch
    {
        Customers => CompanyMembershipPermissionCatalog.ArCustomerEdit,
        Vendors => CompanyMembershipPermissionCatalog.ApVendorEdit,
        _ => null,
    };
}

/// <summary>
/// P2.1 numeric / text bounds applied by the definition validator. Values are
/// deliberately conservative: a custom field is operator-entered metadata, not
/// an unbounded document store.
/// </summary>
public static class CustomFieldBounds
{
    public const int LabelMaxLength = 120;
    public const int FieldKeyMaxLength = 40;
    public const int TextDefaultMaxLength = 500;
    public const int TextareaDefaultMaxLength = 4000;
    public const int MaxLengthUpperBound = 10_000;
    public const int PatternMaxLength = 200;
    public const int MaxSelectOptions = 200;
    public const int DecimalMaxPrecision = 18;
    public const int DecimalDefaultPrecision = 18;
    public const int DecimalMaxScale = 6;
    public const int DecimalDefaultScale = 2;
}

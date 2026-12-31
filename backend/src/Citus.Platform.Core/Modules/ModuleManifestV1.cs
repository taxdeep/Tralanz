using System.Text.Json.Serialization;

namespace Citus.Platform.Core.Modules;

/// <summary>
/// Immutable module manifest contract (v1). Mirrors
/// <c>TRALANZ_MODULE_MANIFEST_V1.md</c> §3 and is the single declaration a
/// module ships to describe its identity, activation, schema, permissions,
/// navigation, posting contract and uninstall policy.
///
/// Serialized verbatim (camelCase) into <c>platform_modules.json.manifest</c>
/// without touching sibling keys owned by the SysAdmin metadata layer.
/// </summary>
public sealed record class ModuleManifestV1
{
    public const int CurrentSchemaVersion = 1;

    public const string PostingContractNone = "none";

    public required int SchemaVersion { get; init; }

    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Human description shown by the company module-flag surfaces.</summary>
    public string Description { get; init; } = string.Empty;

    public required string Category { get; init; }

    public required string Version { get; init; }

    public required ModuleDisplay Display { get; init; }

    public IReadOnlyList<string> DependsOn { get; init; } = Array.Empty<string>();

    public required ModuleActivation Activation { get; init; }

    public required ModuleSchema Schema { get; init; }

    public IReadOnlyList<string> Permissions { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Entities { get; init; } = Array.Empty<string>();

    public IReadOnlyList<ModuleNavContribution> NavContributions { get; init; } = Array.Empty<ModuleNavContribution>();

    public required string PostingContract { get; init; }

    public IReadOnlyList<string> ExtensionPoints { get; init; } = Array.Empty<string>();

    public required string UninstallPolicy { get; init; }
}

public sealed record class ModuleDisplay
{
    public required string Title { get; init; }

    public required string NavSection { get; init; }

    public string? Icon { get; init; }
}

public sealed record class ModuleActivation
{
    public required string Mode { get; init; }

    public bool DefaultEnabled { get; init; }

    public string? TogglePermission { get; init; }
}

public sealed record class ModuleSchema
{
    public IReadOnlyList<string> Migrations { get; init; } = Array.Empty<string>();
}

public sealed record class ModuleNavContribution
{
    public required string Section { get; init; }

    public required string Title { get; init; }

    public required string Href { get; init; }

    public string? ModuleKey { get; init; }
}

public static class ModuleManifestVocabulary
{
    public const string ActivationAlwaysOn = "always_on";
    public const string ActivationCompanyFlag = "company_flag";
    public const string ActivationPolicyTable = "policy_table";

    public const string UninstallBlockIfDataExists = "block_if_data_exists";
    public const string UninstallMetadataOnly = "metadata_only";

    public const string PostingEngineMarker = "Engines.Posting";

    public static IReadOnlySet<string> Categories { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "core",
        "engine",
        "business",
        "platform",
        "ai",
        "connector",
    };

    public static IReadOnlySet<string> ActivationModes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        ActivationAlwaysOn,
        ActivationCompanyFlag,
        ActivationPolicyTable,
    };

    public static IReadOnlySet<string> UninstallPolicies { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        UninstallBlockIfDataExists,
        UninstallMetadataOnly,
    };

    /// <summary>
    /// Stable keys of the business shell's first-level navigation modules
    /// (TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md §21.1). Keys, not display
    /// titles, so relabelling a module never invalidates a manifest. Must
    /// match BusinessNavigationCatalog's NavModule.Key values.
    /// </summary>
    public static IReadOnlySet<string> NavSections { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "dashboard",
        "sales",
        "purchases",
        "banking",
        "accounting",
        "reports",
        "inventory",
        "tasks",
        "settings",
    };
}

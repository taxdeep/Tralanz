namespace Citus.Accounting.Application.CustomFields;

/// <summary>
/// P2.1 field-level permission resolution.
///
/// Model: entity access is the outer gate (a caller must be able to read /
/// edit the entity to read / write its custom field values). A definition's
/// <c>read_permission</c> / <c>write_permission</c>, when set, narrows access
/// further: an empty permission inherits the entity token, a set permission is
/// required in addition to the entity token.
/// </summary>
public static class CustomFieldAccess
{
    public static bool CanReadEntity(string entityName, IReadOnlySet<string> grantedTokens)
    {
        var token = CustomFieldEntityCatalog.EntityReadPermission(entityName);
        return token is not null && grantedTokens.Contains(token);
    }

    public static bool CanWriteEntity(string entityName, IReadOnlySet<string> grantedTokens)
    {
        var token = CustomFieldEntityCatalog.EntityWritePermission(entityName);
        return token is not null && grantedTokens.Contains(token);
    }

    public static bool CanReadField(
        string entityName,
        CustomFieldDefinitionRecord definition,
        IReadOnlySet<string> grantedTokens)
    {
        if (!CanReadEntity(entityName, grantedTokens))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(definition.ReadPermission)
            || grantedTokens.Contains(definition.ReadPermission.ToLowerInvariant());
    }

    public static bool CanWriteField(
        string entityName,
        CustomFieldDefinitionRecord definition,
        IReadOnlySet<string> grantedTokens)
    {
        if (!CanWriteEntity(entityName, grantedTokens))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(definition.WritePermission)
            || grantedTokens.Contains(definition.WritePermission.ToLowerInvariant());
    }

    /// <summary>
    /// Distinct permission tokens that must be evaluated for this entity +
    /// definition set (entity read/write plus every explicit field token).
    /// </summary>
    public static IReadOnlySet<string> TokensToEvaluate(
        string entityName,
        IEnumerable<CustomFieldDefinitionRecord> definitions)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        AddIfPresent(tokens, CustomFieldEntityCatalog.EntityReadPermission(entityName));
        AddIfPresent(tokens, CustomFieldEntityCatalog.EntityWritePermission(entityName));
        foreach (var definition in definitions)
        {
            AddIfPresent(tokens, definition.ReadPermission);
            AddIfPresent(tokens, definition.WritePermission);
        }

        return tokens;
    }

    private static void AddIfPresent(HashSet<string> tokens, string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            tokens.Add(token.Trim().ToLowerInvariant());
        }
    }
}

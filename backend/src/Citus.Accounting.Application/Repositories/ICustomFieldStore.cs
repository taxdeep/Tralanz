using System.Text.Json;
using Citus.Accounting.Application.CustomFields;
using SharedKernel.Identity;

namespace Citus.Accounting.Application.Repositories;

public enum CustomFieldDeleteOutcome
{
    Deleted,
    NotFound,
    HasValues,
}

/// <summary>
/// P2.1 persistence for custom field definitions and side-car values.
/// Implementations must scope every statement to <c>company_id</c> so tenant
/// isolation holds both with and without row-level security.
/// </summary>
public interface ICustomFieldStore
{
    Task<IReadOnlyList<CustomFieldDefinitionRecord>> ListDefinitionsAsync(
        CompanyId companyId,
        string? entityName,
        bool includeInactive,
        CancellationToken cancellationToken);

    Task<CustomFieldDefinitionRecord?> GetDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken);

    Task<CustomFieldDefinitionRecord> CreateDefinitionAsync(
        CompanyId companyId,
        CustomFieldDefinitionDraft draft,
        string? userId,
        CancellationToken cancellationToken);

    Task<CustomFieldDefinitionRecord?> UpdateDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CustomFieldDefinitionDraft draft,
        string? userId,
        CancellationToken cancellationToken);

    Task<CustomFieldDefinitionRecord?> SetDefinitionActiveAsync(
        CompanyId companyId,
        Guid id,
        bool isActive,
        string? userId,
        CancellationToken cancellationToken);

    Task<CustomFieldDeleteOutcome> DeleteDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken);

    Task<CustomFieldValueSnapshot> GetValuesAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Upserts the full replacement value set and appends one
    /// <c>custom_field_value.updated</c> audit row in the same transaction.
    /// <paramref name="auditBefore"/> / <paramref name="auditAfter"/> are the
    /// permission-filtered views written into the audit payload.
    /// </summary>
    Task<CustomFieldValueSnapshot> SaveValuesAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlyDictionary<string, JsonElement> auditBefore,
        IReadOnlyDictionary<string, JsonElement> auditAfter,
        string? actorUserId,
        CancellationToken cancellationToken);
}

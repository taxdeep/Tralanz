using System.Text.Json;
using Citus.Accounting.Application.Abstractions;
using Citus.Accounting.Application.Repositories;
using Modules.CompanyAccess.Memberships;
using Modules.CompanyAccess.Permissions;
using SharedKernel.Identity;

namespace Citus.Accounting.Application.CustomFields;

public enum CustomFieldOperationStatus
{
    Ok,
    Invalid,
    Forbidden,
    NotFound,
    Conflict,
}

public sealed record CustomFieldListOutcome(
    CustomFieldOperationStatus Status,
    IReadOnlyList<CustomFieldDefinitionRecord> Definitions,
    string? Message);

public sealed record CustomFieldDefinitionOutcome(
    CustomFieldOperationStatus Status,
    CustomFieldDefinitionRecord? Definition,
    IReadOnlyList<CustomFieldValidationIssue> Issues,
    string? Message);

public sealed record CustomFieldDeleteResult(CustomFieldDeleteStatus Status, string? Message);

public enum CustomFieldDeleteStatus
{
    Deleted,
    NotFound,
    HasValues,
}

/// <summary>
/// One custom field as seen by a specific caller: only fields the caller may
/// read are ever produced, so a field without read permission never appears in
/// an API response (it is omitted rather than nulled).
/// </summary>
public sealed record CustomFieldFieldView(
    CustomFieldDefinitionRecord Definition,
    JsonElement? Value,
    bool CanWrite);

public sealed record CustomFieldValuesView(
    string EntityName,
    Guid EntityId,
    IReadOnlyList<CustomFieldFieldView> Fields);

public sealed record CustomFieldValuesOutcome(
    CustomFieldOperationStatus Status,
    CustomFieldValuesView? View,
    IReadOnlyDictionary<string, string> FieldErrors,
    string? Message);

/// <summary>
/// P2.1 custom-field use cases: definition management, permission-filtered
/// value reads and full-replacement value writes with audit. Pure
/// orchestration over <see cref="ICustomFieldStore"/>, the counterparty
/// stores (entity existence) and <see cref="IPermissionEvaluator"/>.
/// </summary>
public sealed class CustomFieldWorkflow
{
    private static readonly IReadOnlyDictionary<string, string> NoFieldErrors =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyPayload =
        new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    private readonly ICustomFieldStore _store;
    private readonly ICustomerStore _customers;
    private readonly IVendorStore _vendors;
    private readonly IPermissionEvaluator _permissions;
    private readonly IReadOnlySet<string> _knownPermissions;

    public CustomFieldWorkflow(
        ICustomFieldStore store,
        ICustomerStore customers,
        IVendorStore vendors,
        IPermissionEvaluator permissions,
        IReadOnlySet<string>? knownPermissions = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _customers = customers ?? throw new ArgumentNullException(nameof(customers));
        _vendors = vendors ?? throw new ArgumentNullException(nameof(vendors));
        _permissions = permissions ?? throw new ArgumentNullException(nameof(permissions));
        _knownPermissions = knownPermissions
            ?? CompanyMembershipPermissionCatalog.KnownTokens.ToHashSet(StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------
    // Definition management
    // ------------------------------------------------------------------

    public async Task<CustomFieldListOutcome> ListDefinitionsAsync(
        CompanyId companyId,
        string? entityName,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        string? filter = null;
        if (!string.IsNullOrWhiteSpace(entityName))
        {
            filter = entityName.Trim().ToLowerInvariant();
            if (!CustomFieldEntityCatalog.IsExtendable(filter))
            {
                return new CustomFieldListOutcome(
                    CustomFieldOperationStatus.Invalid,
                    Array.Empty<CustomFieldDefinitionRecord>(),
                    DescribeEntityProblem(filter));
            }
        }

        var definitions = await _store.ListDefinitionsAsync(companyId, filter, includeInactive, cancellationToken);
        return new CustomFieldListOutcome(CustomFieldOperationStatus.Ok, definitions, null);
    }

    public async Task<CustomFieldDefinitionOutcome> CreateDefinitionAsync(
        CompanyId companyId,
        CustomFieldDefinitionDraft? draft,
        UserId? actorUserId,
        CancellationToken cancellationToken)
    {
        var validation = CustomFieldDefinitionValidator.ValidateAndNormalize(draft, _knownPermissions);
        if (!validation.IsValid)
        {
            return new CustomFieldDefinitionOutcome(
                CustomFieldOperationStatus.Invalid,
                null,
                validation.Issues,
                "Custom field definition is invalid.");
        }

        try
        {
            var saved = await _store.CreateDefinitionAsync(
                companyId,
                validation.Normalized!,
                actorUserId?.Value,
                cancellationToken);
            return new CustomFieldDefinitionOutcome(CustomFieldOperationStatus.Ok, saved, Array.Empty<CustomFieldValidationIssue>(), null);
        }
        catch (CustomFieldDuplicateKeyException ex)
        {
            return new CustomFieldDefinitionOutcome(CustomFieldOperationStatus.Conflict, null, Array.Empty<CustomFieldValidationIssue>(), ex.Message);
        }
    }

    public async Task<CustomFieldDefinitionOutcome> UpdateDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CustomFieldDefinitionDraft? draft,
        UserId? actorUserId,
        CancellationToken cancellationToken)
    {
        var validation = CustomFieldDefinitionValidator.ValidateAndNormalize(draft, _knownPermissions);
        if (!validation.IsValid)
        {
            return new CustomFieldDefinitionOutcome(
                CustomFieldOperationStatus.Invalid,
                null,
                validation.Issues,
                "Custom field definition is invalid.");
        }

        try
        {
            var updated = await _store.UpdateDefinitionAsync(
                companyId,
                id,
                validation.Normalized!,
                actorUserId?.Value,
                cancellationToken);
            return updated is null
                ? NotFoundDefinition()
                : new CustomFieldDefinitionOutcome(CustomFieldOperationStatus.Ok, updated, Array.Empty<CustomFieldValidationIssue>(), null);
        }
        catch (CustomFieldDuplicateKeyException ex)
        {
            return new CustomFieldDefinitionOutcome(CustomFieldOperationStatus.Conflict, null, Array.Empty<CustomFieldValidationIssue>(), ex.Message);
        }
    }

    public async Task<CustomFieldDefinitionOutcome> SetDefinitionActiveAsync(
        CompanyId companyId,
        Guid id,
        bool isActive,
        UserId? actorUserId,
        CancellationToken cancellationToken)
    {
        var updated = await _store.SetDefinitionActiveAsync(companyId, id, isActive, actorUserId?.Value, cancellationToken);
        return updated is null
            ? NotFoundDefinition()
            : new CustomFieldDefinitionOutcome(CustomFieldOperationStatus.Ok, updated, Array.Empty<CustomFieldValidationIssue>(), null);
    }

    public async Task<CustomFieldDeleteResult> DeleteDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var outcome = await _store.DeleteDefinitionAsync(companyId, id, cancellationToken);
        return outcome switch
        {
            CustomFieldDeleteOutcome.Deleted => new CustomFieldDeleteResult(CustomFieldDeleteStatus.Deleted, null),
            CustomFieldDeleteOutcome.HasValues => new CustomFieldDeleteResult(
                CustomFieldDeleteStatus.HasValues,
                "This custom field still has values on one or more records. Deactivate it instead of deleting it."),
            _ => new CustomFieldDeleteResult(
                CustomFieldDeleteStatus.NotFound,
                "Custom field definition was not found in the active company."),
        };
    }

    // ------------------------------------------------------------------
    // Value read / write
    // ------------------------------------------------------------------

    public async Task<CustomFieldValuesOutcome> GetValuesAsync(
        CompanyId companyId,
        UserId userId,
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken)
    {
        var normalizedEntity = NormalizeEntity(entityName);
        if (!CustomFieldEntityCatalog.IsExtendable(normalizedEntity))
        {
            return InvalidValues(DescribeEntityProblem(normalizedEntity));
        }

        if (!await EntityExistsAsync(companyId, normalizedEntity, entityId, cancellationToken))
        {
            return NotFoundValues($"The {normalizedEntity} record was not found in the active company.");
        }

        var definitions = await _store.ListDefinitionsAsync(companyId, normalizedEntity, includeInactive: false, cancellationToken);
        var granted = await ResolveGrantedTokensAsync(companyId, userId, normalizedEntity, definitions, cancellationToken);
        if (!CustomFieldAccess.CanReadEntity(normalizedEntity, granted))
        {
            return ForbiddenValues($"You do not have permission to read {normalizedEntity} custom fields.");
        }

        var snapshot = await _store.GetValuesAsync(companyId, normalizedEntity, entityId, cancellationToken);
        var view = BuildView(normalizedEntity, entityId, definitions, snapshot.Values, granted);
        return new CustomFieldValuesOutcome(CustomFieldOperationStatus.Ok, view, NoFieldErrors, null);
    }

    public async Task<CustomFieldValuesOutcome> SaveValuesAsync(
        CompanyId companyId,
        UserId userId,
        string entityName,
        Guid entityId,
        IReadOnlyDictionary<string, JsonElement>? submitted,
        CancellationToken cancellationToken)
    {
        var normalizedEntity = NormalizeEntity(entityName);
        if (!CustomFieldEntityCatalog.IsExtendable(normalizedEntity))
        {
            return InvalidValues(DescribeEntityProblem(normalizedEntity));
        }

        if (!await EntityExistsAsync(companyId, normalizedEntity, entityId, cancellationToken))
        {
            return NotFoundValues($"The {normalizedEntity} record was not found in the active company.");
        }

        var allDefinitions = await _store.ListDefinitionsAsync(companyId, normalizedEntity, includeInactive: true, cancellationToken);
        var granted = await ResolveGrantedTokensAsync(companyId, userId, normalizedEntity, allDefinitions, cancellationToken);
        if (!CustomFieldAccess.CanWriteEntity(normalizedEntity, granted))
        {
            return ForbiddenValues($"You do not have permission to edit {normalizedEntity} custom fields.");
        }

        var payload = submitted ?? EmptyPayload;
        var activeByKey = allDefinitions
            .Where(definition => definition.IsActive)
            .ToDictionary(definition => definition.FieldKey, StringComparer.Ordinal);
        var inactiveKeys = allDefinitions
            .Where(definition => !definition.IsActive)
            .Select(definition => definition.FieldKey)
            .ToHashSet(StringComparer.Ordinal);

        var submittedKeys = payload.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray();

        // Field-level write permission is checked before value validation so a
        // caller never learns whether a hidden field's value would be valid.
        foreach (var key in submittedKeys)
        {
            if (activeByKey.TryGetValue(key, out var definition) &&
                !CustomFieldAccess.CanWriteField(normalizedEntity, definition, granted))
            {
                return ForbiddenValues($"You do not have permission to write custom field '{key}'.");
            }
        }

        var fieldErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in submittedKeys)
        {
            if (!activeByKey.ContainsKey(key) && !inactiveKeys.Contains(key))
            {
                fieldErrors[key] = $"Unknown custom field '{key}' for '{normalizedEntity}'.";
            }
        }

        if (fieldErrors.Count > 0)
        {
            return InvalidValues(fieldErrors, "One or more custom fields are not recognized.");
        }

        var snapshot = await _store.GetValuesAsync(companyId, normalizedEntity, entityId, cancellationToken);

        // Full-replacement semantics: writable active fields start empty and are
        // re-populated only from the submission (an omitted field is cleared).
        // Values for inactive definitions and for active fields the actor cannot
        // write are carried over untouched.
        var finalValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in snapshot.Values)
        {
            if (activeByKey.TryGetValue(pair.Key, out var existing) &&
                CustomFieldAccess.CanWriteField(normalizedEntity, existing, granted))
            {
                continue;
            }

            finalValues[pair.Key] = pair.Value;
        }

        foreach (var key in submittedKeys)
        {
            // Values submitted for a deactivated definition are ignored without error.
            if (!activeByKey.TryGetValue(key, out var definition))
            {
                continue;
            }

            var check = CustomFieldValueValidator.Check(
                definition.FieldType,
                definition.Options,
                definition.Validation,
                payload[key]);
            if (!check.IsValid)
            {
                fieldErrors[key] = check.ErrorMessage ?? "Invalid value.";
                continue;
            }

            if (check.Normalized is null)
            {
                finalValues.Remove(key);
            }
            else
            {
                finalValues[key] = check.Normalized.Value;
            }
        }

        foreach (var definition in activeByKey.Values)
        {
            // Required is only enforced for fields the actor can write — a member
            // who cannot edit a field cannot be expected to satisfy it.
            if (definition.Validation.Required &&
                CustomFieldAccess.CanWriteField(normalizedEntity, definition, granted) &&
                !finalValues.ContainsKey(definition.FieldKey) &&
                !fieldErrors.ContainsKey(definition.FieldKey))
            {
                fieldErrors[definition.FieldKey] = $"'{definition.Label}' is required.";
            }
        }

        if (fieldErrors.Count > 0)
        {
            return InvalidValues(fieldErrors, "One or more custom field values are invalid.");
        }

        // Audit payload only carries fields the actor is allowed to read.
        var readableKeys = activeByKey.Values
            .Where(definition => CustomFieldAccess.CanReadField(normalizedEntity, definition, granted))
            .Select(definition => definition.FieldKey)
            .ToHashSet(StringComparer.Ordinal);
        var auditBefore = snapshot.Values
            .Where(pair => readableKeys.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var auditAfter = finalValues
            .Where(pair => readableKeys.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        var saved = await _store.SaveValuesAsync(
            companyId,
            normalizedEntity,
            entityId,
            finalValues,
            auditBefore,
            auditAfter,
            userId.Value,
            cancellationToken);

        var activeDefinitions = allDefinitions.Where(definition => definition.IsActive).ToArray();
        var view = BuildView(normalizedEntity, entityId, activeDefinitions, saved.Values, granted);
        return new CustomFieldValuesOutcome(CustomFieldOperationStatus.Ok, view, NoFieldErrors, null);
    }

    // ------------------------------------------------------------------
    // API-key read (P2.3)
    // ------------------------------------------------------------------

    /// <summary>
    /// Read-only custom-field view for an API key principal. API keys cannot
    /// be mapped to fine-grained user permissions, so only active definitions
    /// with no <c>read_permission</c> are ever exposed; restricted fields are
    /// omitted rather than nulled. Entity writes are never available to keys.
    /// </summary>
    public async Task<CustomFieldValuesOutcome> GetValuesForApiKeyAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken)
    {
        var normalizedEntity = NormalizeEntity(entityName);
        if (!CustomFieldEntityCatalog.IsExtendable(normalizedEntity))
        {
            return InvalidValues(DescribeEntityProblem(normalizedEntity));
        }

        if (!await EntityExistsAsync(companyId, normalizedEntity, entityId, cancellationToken))
        {
            return NotFoundValues($"The {normalizedEntity} record was not found in the active company.");
        }

        var definitions = await _store.ListDefinitionsAsync(companyId, normalizedEntity, includeInactive: false, cancellationToken);
        var snapshot = await _store.GetValuesAsync(companyId, normalizedEntity, entityId, cancellationToken);
        var fields = definitions
            .Where(definition => definition.IsActive && string.IsNullOrWhiteSpace(definition.ReadPermission))
            .OrderBy(definition => definition.DisplayOrder)
            .ThenBy(definition => definition.FieldKey, StringComparer.Ordinal)
            .Select(definition => new CustomFieldFieldView(
                definition,
                snapshot.Values.TryGetValue(definition.FieldKey, out var value) ? value : null,
                CanWrite: false))
            .ToArray();

        return new CustomFieldValuesOutcome(
            CustomFieldOperationStatus.Ok,
            new CustomFieldValuesView(normalizedEntity, entityId, fields),
            NoFieldErrors,
            null);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task<bool> EntityExistsAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken) => entityName switch
    {
        CustomFieldEntityCatalog.Customers =>
            await _customers.GetByIdAsync(companyId, entityId, cancellationToken) is not null,
        CustomFieldEntityCatalog.Vendors =>
            await _vendors.GetByIdAsync(companyId, entityId, cancellationToken) is not null,
        _ => false,
    };

    private async Task<IReadOnlySet<string>> ResolveGrantedTokensAsync(
        CompanyId companyId,
        UserId userId,
        string entityName,
        IReadOnlyList<CustomFieldDefinitionRecord> definitions,
        CancellationToken cancellationToken)
    {
        var tokens = CustomFieldAccess.TokensToEvaluate(entityName, definitions);
        var granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            if (await _permissions.CanAsync(companyId, userId, token, cancellationToken))
            {
                granted.Add(token);
            }
        }

        return granted;
    }

    private static CustomFieldValuesView BuildView(
        string entityName,
        Guid entityId,
        IReadOnlyList<CustomFieldDefinitionRecord> definitions,
        IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlySet<string> granted)
    {
        var fields = definitions
            .Where(definition => definition.IsActive && CustomFieldAccess.CanReadField(entityName, definition, granted))
            .OrderBy(definition => definition.DisplayOrder)
            .ThenBy(definition => definition.FieldKey, StringComparer.Ordinal)
            .Select(definition => new CustomFieldFieldView(
                definition,
                values.TryGetValue(definition.FieldKey, out var value) ? value : null,
                CustomFieldAccess.CanWriteField(entityName, definition, granted)))
            .ToArray();
        return new CustomFieldValuesView(entityName, entityId, fields);
    }

    private static string NormalizeEntity(string? entityName) =>
        (entityName ?? string.Empty).Trim().ToLowerInvariant();

    private static string DescribeEntityProblem(string entityName)
    {
        if (CustomFieldEntityCatalog.IsForbidden(entityName))
        {
            return $"Entity '{entityName}' is protected accounting or identity data and cannot carry custom fields.";
        }

        return $"Entity '{entityName}' is not in the custom-field whitelist ({string.Join(", ", CustomFieldEntityCatalog.ExtendableEntities)}).";
    }

    private static CustomFieldDefinitionOutcome NotFoundDefinition() =>
        new(
            CustomFieldOperationStatus.NotFound,
            null,
            Array.Empty<CustomFieldValidationIssue>(),
            "Custom field definition was not found in the active company.");

    private static CustomFieldValuesOutcome InvalidValues(string message) =>
        new(CustomFieldOperationStatus.Invalid, null, NoFieldErrors, message);

    private static CustomFieldValuesOutcome InvalidValues(IReadOnlyDictionary<string, string> fieldErrors, string message) =>
        new(CustomFieldOperationStatus.Invalid, null, fieldErrors, message);

    private static CustomFieldValuesOutcome ForbiddenValues(string message) =>
        new(CustomFieldOperationStatus.Forbidden, null, NoFieldErrors, message);

    private static CustomFieldValuesOutcome NotFoundValues(string message) =>
        new(CustomFieldOperationStatus.NotFound, null, NoFieldErrors, message);
}

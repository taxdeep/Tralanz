using System.Text.Json;
using Citus.Accounting.Api.Authorization;
using Citus.Accounting.Application.CustomFields;
using Modules.CompanyAccess.Memberships;
using UiCustomFields = Citus.Ui.Shared.Business;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// P2.1 custom fields: definition management (settings.custom_fields.*) and
/// permission-filtered per-entity values.
///
/// Value endpoints carry no static token filter: access is derived from the
/// entity (customers -> ar.customer.view/edit, vendors -> ap.vendor.view/edit)
/// and narrowed per field by read_permission / write_permission inside
/// <see cref="CustomFieldWorkflow"/>. Status convention: 401 no session,
/// 403 missing entity/field permission, 404 unknown entity or entity not in
/// the active company, 409 duplicate key or deleting an in-use definition,
/// 422 invalid entity / definition / value.
/// </summary>
internal static class CustomFieldsEndpoints
{
    public static void MapCustomFieldsEndpoints(this RouteGroupBuilder accounting)
    {
        // ------------------------------------------------------------------
        // Definition management
        // ------------------------------------------------------------------

        accounting.MapGet(
            "/custom-fields",
            async (
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken,
                string? entityName = null,
                bool? includeInactive = null) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.ListDefinitionsAsync(
                    session.ActiveCompanyId,
                    entityName,
                    includeInactive ?? false,
                    cancellationToken);
                return outcome.Status == CustomFieldOperationStatus.Ok
                    ? Results.Ok(outcome.Definitions.Select(ToSummary).ToArray())
                    : Results.Json(
                        new { message = outcome.Message, issues = Array.Empty<object>() },
                        statusCode: StatusCodes.Status422UnprocessableEntity);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsCustomFieldsView);

        accounting.MapPost(
            "/custom-fields",
            async (
                CustomFieldDefinitionRequest request,
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.CreateDefinitionAsync(
                    session.ActiveCompanyId,
                    ToDraft(request),
                    session.UserId,
                    cancellationToken);
                return outcome.Status == CustomFieldOperationStatus.Ok
                    ? Results.Created($"/accounting/custom-fields/{outcome.Definition!.Id:D}", ToSummary(outcome.Definition!))
                    : DefinitionFailure(outcome);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsCustomFieldsManage);

        accounting.MapPut(
            "/custom-fields/{id:guid}",
            async (
                Guid id,
                CustomFieldDefinitionRequest request,
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.UpdateDefinitionAsync(
                    session.ActiveCompanyId,
                    id,
                    ToDraft(request),
                    session.UserId,
                    cancellationToken);
                return outcome.Status == CustomFieldOperationStatus.Ok
                    ? Results.Ok(ToSummary(outcome.Definition!))
                    : DefinitionFailure(outcome);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsCustomFieldsManage);

        accounting.MapPost(
            "/custom-fields/{id:guid}/activate",
            (Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken) =>
                SetActiveAsync(id, isActive: true, sessionAccessor, workflow, cancellationToken))
            .RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsCustomFieldsManage);

        accounting.MapPost(
            "/custom-fields/{id:guid}/deactivate",
            (Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken) =>
                SetActiveAsync(id, isActive: false, sessionAccessor, workflow, cancellationToken))
            .RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsCustomFieldsManage);

        accounting.MapDelete(
            "/custom-fields/{id:guid}",
            async (
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var result = await workflow.DeleteDefinitionAsync(session.ActiveCompanyId, id, cancellationToken);
                return result.Status switch
                {
                    CustomFieldDeleteStatus.Deleted => Results.NoContent(),
                    CustomFieldDeleteStatus.HasValues => Results.Conflict(new { message = result.Message }),
                    _ => Results.NotFound(new { message = result.Message }),
                };
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsCustomFieldsManage);

        // ------------------------------------------------------------------
        // Per-entity values
        // ------------------------------------------------------------------

        accounting.MapGet(
            "/custom-field-values/{entityName}/{entityId:guid}",
            async (
                string entityName,
                Guid entityId,
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.GetValuesAsync(
                    session.ActiveCompanyId,
                    session.UserId,
                    entityName,
                    entityId,
                    cancellationToken);
                return outcome.Status == CustomFieldOperationStatus.Ok
                    ? Results.Ok(ToValueSet(outcome.View!))
                    : ValuesFailure(outcome);
            });

        accounting.MapPut(
            "/custom-field-values/{entityName}/{entityId:guid}",
            async (
                string entityName,
                Guid entityId,
                CustomFieldValuesRequest request,
                BusinessSessionContextAccessor sessionAccessor,
                CustomFieldWorkflow workflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var outcome = await workflow.SaveValuesAsync(
                    session.ActiveCompanyId,
                    session.UserId,
                    entityName,
                    entityId,
                    request.Values,
                    cancellationToken);
                return outcome.Status == CustomFieldOperationStatus.Ok
                    ? Results.Ok(ToValueSet(outcome.View!))
                    : ValuesFailure(outcome);
            });
    }

    private static async Task<IResult> SetActiveAsync(
        Guid id,
        bool isActive,
        BusinessSessionContextAccessor sessionAccessor,
        CustomFieldWorkflow workflow,
        CancellationToken cancellationToken)
    {
        if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
        {
            return unauthorized!;
        }

        var outcome = await workflow.SetDefinitionActiveAsync(
            session.ActiveCompanyId,
            id,
            isActive,
            session.UserId,
            cancellationToken);
        return outcome.Status == CustomFieldOperationStatus.Ok
            ? Results.Ok(ToSummary(outcome.Definition!))
            : DefinitionFailure(outcome);
    }

    private static bool TryResolveSession(
        BusinessSessionContextAccessor accessor,
        out BusinessSessionContext session,
        out IResult? unauthorized)
    {
        var current = accessor.Current;
        if (current is null || string.IsNullOrEmpty(current.ActiveCompanyId.Value))
        {
            session = null!;
            unauthorized = Results.Unauthorized();
            return false;
        }

        session = current;
        unauthorized = null;
        return true;
    }

    private static IResult DefinitionFailure(CustomFieldDefinitionOutcome outcome) => outcome.Status switch
    {
        CustomFieldOperationStatus.Invalid => Results.Json(
            new
            {
                message = outcome.Message,
                fieldErrors = outcome.Issues
                    .Where(issue => !string.IsNullOrEmpty(issue.FieldKey))
                    .GroupBy(issue => issue.FieldKey!, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First().Message, StringComparer.Ordinal),
                issues = outcome.Issues
                    .Select(issue => new { code = issue.Code, fieldKey = issue.FieldKey, message = issue.Message })
                    .ToArray(),
            },
            statusCode: StatusCodes.Status422UnprocessableEntity),
        CustomFieldOperationStatus.Conflict => Results.Conflict(new { message = outcome.Message }),
        CustomFieldOperationStatus.NotFound => Results.NotFound(new { message = outcome.Message }),
        CustomFieldOperationStatus.Forbidden => Results.Json(
            new { message = outcome.Message },
            statusCode: StatusCodes.Status403Forbidden),
        _ => Results.Problem(detail: outcome.Message, statusCode: StatusCodes.Status500InternalServerError),
    };

    private static IResult ValuesFailure(CustomFieldValuesOutcome outcome) => outcome.Status switch
    {
        CustomFieldOperationStatus.Invalid => Results.Json(
            new { message = outcome.Message, fieldErrors = outcome.FieldErrors },
            statusCode: StatusCodes.Status422UnprocessableEntity),
        CustomFieldOperationStatus.Forbidden => Results.Json(
            new { message = outcome.Message },
            statusCode: StatusCodes.Status403Forbidden),
        CustomFieldOperationStatus.NotFound => Results.NotFound(new { message = outcome.Message }),
        CustomFieldOperationStatus.Conflict => Results.Conflict(new { message = outcome.Message }),
        _ => Results.Problem(detail: outcome.Message, statusCode: StatusCodes.Status500InternalServerError),
    };

    private static CustomFieldDefinitionDraft ToDraft(CustomFieldDefinitionRequest request) => new(
        request.EntityName ?? string.Empty,
        request.FieldKey ?? string.Empty,
        request.Label ?? string.Empty,
        request.FieldType ?? string.Empty,
        (request.Options ?? Array.Empty<CustomFieldOptionRequest>())
            .Select(option => new CustomFieldOption(option?.Value ?? string.Empty, option?.Label ?? string.Empty))
            .ToArray(),
        new CustomFieldValidationRules
        {
            MaxLength = request.Validation?.MaxLength,
            Pattern = request.Validation?.Pattern,
            Min = request.Validation?.Min,
            Max = request.Validation?.Max,
            Precision = request.Validation?.Precision,
            Scale = request.Validation?.Scale,
            Required = request.Validation?.Required ?? false,
            DefaultValue = request.Validation?.DefaultValue,
        },
        request.ReadPermission,
        request.WritePermission,
        request.DisplayOrder ?? 0,
        request.IsActive ?? true);

    private static UiCustomFields.CustomFieldDefinitionSummary ToSummary(CustomFieldDefinitionRecord record) => new()
    {
        Id = record.Id,
        EntityName = record.EntityName,
        FieldKey = record.FieldKey,
        Label = record.Label,
        FieldType = record.FieldType,
        Options = record.Options
            .Select(option => new UiCustomFields.CustomFieldOption(option.Value, option.Label))
            .ToArray(),
        Validation = ToValidation(record.Validation),
        ReadPermission = record.ReadPermission,
        WritePermission = record.WritePermission,
        DisplayOrder = record.DisplayOrder,
        IsActive = record.IsActive,
        CreatedAt = record.CreatedAt,
        CreatedByUserId = record.CreatedByUserId,
        UpdatedAt = record.UpdatedAt,
        UpdatedByUserId = record.UpdatedByUserId,
    };

    private static UiCustomFields.CustomFieldValueSetSummary ToValueSet(CustomFieldValuesView view) => new()
    {
        EntityName = view.EntityName,
        EntityId = view.EntityId,
        Fields = view.Fields.Select(field => new UiCustomFields.CustomFieldFieldSummary
        {
            FieldKey = field.Definition.FieldKey,
            Label = field.Definition.Label,
            FieldType = field.Definition.FieldType,
            Options = field.Definition.Options
                .Select(option => new UiCustomFields.CustomFieldOption(option.Value, option.Label))
                .ToArray(),
            Validation = ToValidation(field.Definition.Validation),
            CanWrite = field.CanWrite,
            Value = field.Value,
        }).ToArray(),
    };

    private static UiCustomFields.CustomFieldValidation ToValidation(CustomFieldValidationRules rules) => new()
    {
        MaxLength = rules.MaxLength,
        Pattern = rules.Pattern,
        Min = rules.Min,
        Max = rules.Max,
        Precision = rules.Precision,
        Scale = rules.Scale,
        Required = rules.Required,
        DefaultValue = rules.DefaultValue,
    };

    internal sealed record CustomFieldDefinitionRequest(
        string? EntityName,
        string? FieldKey,
        string? Label,
        string? FieldType,
        IReadOnlyList<CustomFieldOptionRequest>? Options,
        CustomFieldValidationRequest? Validation,
        string? ReadPermission,
        string? WritePermission,
        int? DisplayOrder,
        bool? IsActive);

    internal sealed record CustomFieldOptionRequest(string? Value, string? Label);

    internal sealed record CustomFieldValidationRequest(
        int? MaxLength,
        string? Pattern,
        string? Min,
        string? Max,
        int? Precision,
        int? Scale,
        bool? Required,
        string? DefaultValue);

    internal sealed record CustomFieldValuesRequest(IReadOnlyDictionary<string, JsonElement>? Values);
}

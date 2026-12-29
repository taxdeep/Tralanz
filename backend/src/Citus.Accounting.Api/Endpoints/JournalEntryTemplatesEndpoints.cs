using Citus.Accounting.Api;
using Citus.Accounting.Api.Authorization;
using Citus.Accounting.Application.Repositories;
using Citus.Accounting.Domain.Common;
using Modules.CompanyAccess.Memberships;
using static Citus.Accounting.Api.AccountingEndpointHelpers;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// Journal entry templates and the "Repeat last manual journal" quick-entry
/// query. All company/user identity comes from the signed business session —
/// a caller-supplied companyId is only accepted when it matches the session.
/// Templates never post anything; they only return editable draft lines.
/// </summary>
internal static class JournalEntryTemplatesEndpoints
{
    public static void MapJournalEntryTemplatesEndpoints(this RouteGroupBuilder accounting)
    {
        accounting.MapGet(
            "/journal-entry-templates",
            async (
                BusinessSessionContextAccessor sessionAccessor,
                IJournalEntryTemplateStore store,
                CancellationToken cancellationToken,
                bool activeOnly = true) =>
            {
                if (!TryResolveSession(sessionAccessor, out var companyId, out var unauthorized))
                {
                    return unauthorized!;
                }

                var templates = await store.ListAsync(companyId, activeOnly, cancellationToken);
                return Results.Ok(templates);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.GlJournalPost);

        accounting.MapGet(
            "/journal-entry-templates/{templateId:guid}",
            async (
                Guid templateId,
                BusinessSessionContextAccessor sessionAccessor,
                IJournalEntryTemplateStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var companyId, out var unauthorized))
                {
                    return unauthorized!;
                }

                var template = await store.GetAsync(companyId, templateId, cancellationToken);
                return template is null
                    ? Results.NotFound(new { message = "Journal entry template was not found in the active company." })
                    : Results.Ok(template);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.GlJournalPost);

        accounting.MapPost(
            "/journal-entry-templates",
            async (
                TemplateWriteRequest request,
                BusinessSessionContextAccessor sessionAccessor,
                IJournalEntryTemplateStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var companyId, out var unauthorized))
                {
                    return unauthorized!;
                }

                try
                {
                    var template = await store.CreateAsync(
                        companyId,
                        request.Name ?? string.Empty,
                        request.Description,
                        ToStoreLines(request.Lines),
                        sessionAccessor.Current?.UserId.Value,
                        cancellationToken);
                    return Results.Created($"/accounting/journal-entry-templates/{template.Id:D}", template);
                }
                catch (InvalidOperationException ex)
                {
                    return AccountingOperationBadRequest(ex);
                }
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.GlJournalPost);

        accounting.MapPut(
            "/journal-entry-templates/{templateId:guid}",
            async (
                Guid templateId,
                TemplateWriteRequest request,
                BusinessSessionContextAccessor sessionAccessor,
                IJournalEntryTemplateStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var companyId, out var unauthorized))
                {
                    return unauthorized!;
                }

                try
                {
                    var template = await store.UpdateAsync(
                        companyId,
                        templateId,
                        request.Name ?? string.Empty,
                        request.Description,
                        ToStoreLines(request.Lines),
                        request.IsActive ?? true,
                        sessionAccessor.Current?.UserId.Value,
                        cancellationToken);
                    return template is null
                        ? Results.NotFound(new { message = "Journal entry template was not found in the active company." })
                        : Results.Ok(template);
                }
                catch (InvalidOperationException ex)
                {
                    return AccountingOperationBadRequest(ex);
                }
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.GlJournalPost);

        accounting.MapDelete(
            "/journal-entry-templates/{templateId:guid}",
            async (
                Guid templateId,
                BusinessSessionContextAccessor sessionAccessor,
                IJournalEntryTemplateStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var companyId, out var unauthorized))
                {
                    return unauthorized!;
                }

                return await store.DeleteAsync(companyId, templateId, cancellationToken)
                    ? Results.NoContent()
                    : Results.NotFound(new { message = "Journal entry template was not found in the active company." });
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.GlJournalPost);

        accounting.MapGet(
            "/journal-entry-repeat/last",
            async (
                BusinessSessionContextAccessor sessionAccessor,
                IJournalEntryReviewRepository repository,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var companyId, out var unauthorized))
                {
                    return unauthorized!;
                }

                var draft = await repository.GetLastManualJournalAsync(companyId, cancellationToken);
                return draft is null
                    ? Results.NotFound(new { message = "No posted manual journal is available to repeat in this company." })
                    : Results.Ok(draft);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.GlJournalPost);
    }

    private static bool TryResolveSession(
        BusinessSessionContextAccessor accessor,
        out CompanyId companyId,
        out IResult? unauthorized)
    {
        var session = accessor.Current;
        if (session is null || string.IsNullOrEmpty(session.ActiveCompanyId.Value))
        {
            companyId = default;
            unauthorized = Results.Unauthorized();
            return false;
        }

        companyId = session.ActiveCompanyId;
        unauthorized = null;
        return true;
    }

    private static IReadOnlyList<JournalEntryTemplateLine> ToStoreLines(
        IReadOnlyList<TemplateLineRequest>? lines)
    {
        if (lines is null)
        {
            return Array.Empty<JournalEntryTemplateLine>();
        }

        return lines.Select((line, index) => new JournalEntryTemplateLine(
            line.LineNumber > 0 ? line.LineNumber : index + 1,
            line.AccountId,
            line.AccountCode ?? string.Empty,
            line.AccountName ?? string.Empty,
            line.Direction ?? string.Empty,
            line.AmountMode ?? "blank",
            line.Amount,
            line.Description ?? string.Empty,
            line.Memo ?? string.Empty)).ToArray();
    }

    internal sealed record TemplateWriteRequest(
        string? Name,
        string? Description,
        IReadOnlyList<TemplateLineRequest>? Lines,
        bool? IsActive);

    internal sealed record TemplateLineRequest(
        int LineNumber,
        Guid AccountId,
        string AccountCode,
        string AccountName,
        string Direction,
        string AmountMode,
        decimal Amount,
        string Description,
        string Memo);
}

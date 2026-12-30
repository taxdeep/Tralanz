using System.Globalization;
using System.Text;
using System.Text.Json;
using Citus.Accounting.Api.Authorization;
using Citus.Accounting.Api.Imports;
using Citus.Platform.Core.Imports;
using Citus.Platform.Core.Jobs;
using Modules.CompanyAccess.Memberships;

namespace Citus.Accounting.Api.Endpoints;

/// <summary>
/// P2.5 staged CSV imports under <c>/accounting/imports</c>: upload, mapping,
/// validation, preview, commit through the job center and error CSV export.
/// Session-authenticated; view requires <c>settings.imports.view</c> and all
/// mutations require <c>settings.imports.manage</c>. Company identity always
/// comes from the business session.
/// </summary>
internal static class PlatformImportsEndpoints
{
    private const string Cdv = "application/json";

    public static RouteGroupBuilder MapPlatformImportsEndpoints(this RouteGroupBuilder accounting)
    {
        accounting.MapGet(
            "/imports/kinds",
            (ImportKindCatalog catalog, BusinessSessionContextAccessor sessionAccessor) =>
            {
                if (!TryResolveSession(sessionAccessor, out _, out var unauthorized))
                {
                    return unauthorized!;
                }

                return Results.Ok(catalog.All.Select(ToKindSummary).ToArray());
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsView);

        accounting.MapGet(
            "/imports",
            async (
                HttpContext httpContext,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                CancellationToken cancellationToken,
                int? page = null,
                int? pageSize = null) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var resolvedPage = Math.Max(1, page ?? 1);
                var resolvedPageSize = Math.Clamp(pageSize ?? 25, 1, 100);
                var result = await store.ListBatchesAsync(
                    session.ActiveCompanyId.Value,
                    (resolvedPage - 1) * resolvedPageSize,
                    resolvedPageSize,
                    cancellationToken);

                httpContext.Response.Headers["X-Total-Count"] = result.Total.ToString(CultureInfo.InvariantCulture);
                return Results.Ok(result.Items.Select(ToSummary).ToArray());
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsView);

        accounting.MapPost(
            "/imports",
            async (
                HttpContext httpContext,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                ImportKindCatalog catalog,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                if (!httpContext.Request.HasFormContentType)
                {
                    return Problem(
                        StatusCodes.Status422UnprocessableEntity,
                        "A multipart/form-data upload with a 'file' field is required.");
                }

                IFormCollection form;
                try
                {
                    form = await httpContext.Request.ReadFormAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, "The multipart upload could not be read.");
                }

                var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
                if (file is null || file.Length == 0)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, "A non-empty CSV file is required.");
                }

                if (file.Length > ImportLimits.MaxFileBytes)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, "CSV file must be 5 MB or smaller.");
                }

                var kindValue = form["kind"].ToString();
                if (string.IsNullOrWhiteSpace(kindValue))
                {
                    kindValue = httpContext.Request.Query["kind"].ToString();
                }

                if (!catalog.TryGet(kindValue, out var kind))
                {
                    return Problem(
                        StatusCodes.Status422UnprocessableEntity,
                        string.IsNullOrWhiteSpace(kindValue)
                            ? "Import kind is required."
                            : $"Unknown import kind '{kindValue.Trim()}'.");
                }

                byte[]? bytes;
                await using (var stream = file.OpenReadStream())
                {
                    bytes = await ReadLimitedAsync(stream, ImportLimits.MaxFileBytes, cancellationToken);
                }

                if (bytes is null)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, "CSV file must be 5 MB or smaller.");
                }

                string text;
                try
                {
                    text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                        .GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, "CSV file must be UTF-8 encoded.");
                }

                ImportCsvDocument document;
                try
                {
                    document = ImportCsv.Parse(text);
                }
                catch (ImportCsvException ex)
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, ex.Message);
                }

                var fileName = NormalizeFileName(file.FileName);
                var batch = await store.CreateBatchAsync(
                    session.ActiveCompanyId.Value,
                    session.UserId.Value,
                    kind.Kind,
                    fileName,
                    document.Headers,
                    document.Rows,
                    cancellationToken);

                var detail = await BuildDetailAsync(store, session.ActiveCompanyId.Value, batch, cancellationToken);
                return Results.Created($"/accounting/imports/{batch.Id:D}", detail);
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsManage);

        accounting.MapGet(
            "/imports/{id:guid}",
            async (
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var batch = await store.GetBatchAsync(session.ActiveCompanyId.Value, id, cancellationToken);
                if (batch is null)
                {
                    return Problem(StatusCodes.Status404NotFound, "Import batch was not found in the active company.");
                }

                return Results.Ok(await BuildDetailAsync(store, session.ActiveCompanyId.Value, batch, cancellationToken));
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsView);

        accounting.MapPost(
            "/imports/{id:guid}/map",
            async (
                Guid id,
                Dictionary<string, string?>? mapping,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                ImportWorkflow workflow,
                ImportKindCatalog catalog,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var companyId = session.ActiveCompanyId.Value;
                var batch = await store.GetBatchAsync(companyId, id, cancellationToken);
                if (batch is null)
                {
                    return Problem(StatusCodes.Status404NotFound, "Import batch was not found in the active company.");
                }

                if (!ImportBatchStatuses.CanMap(batch.Status))
                {
                    return Problem(
                        StatusCodes.Status409Conflict,
                        $"Import batch in status '{batch.Status}' cannot be remapped.");
                }

                if (!catalog.TryGet(batch.Kind, out var kind))
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, $"Unknown import kind '{batch.Kind}'.");
                }

                var submitted = ConvertMapping(mapping);
                var validated = workflow.ValidateMapping(
                    kind,
                    ImportBatchJson.ReadColumns(batch.Summary),
                    submitted);
                if (!validated.IsValid)
                {
                    return ValidationProblem(validated.Errors);
                }

                var saved = await store.SaveMappingAsync(
                    companyId,
                    id,
                    session.UserId.Value,
                    validated.Mapping,
                    cancellationToken);
                if (saved is null)
                {
                    return Problem(
                        StatusCodes.Status409Conflict,
                        "Import batch changed while the mapping was being saved.");
                }

                return Results.Ok(await BuildDetailAsync(store, companyId, saved, cancellationToken));
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsManage);

        accounting.MapPost(
            "/imports/{id:guid}/validate",
            async (
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                ImportWorkflow workflow,
                ImportKindCatalog catalog,
                JobWorkflow jobWorkflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var companyId = session.ActiveCompanyId.Value;
                var batch = await store.GetBatchAsync(companyId, id, cancellationToken);
                if (batch is null)
                {
                    return Problem(StatusCodes.Status404NotFound, "Import batch was not found in the active company.");
                }

                if (!ImportBatchStatuses.CanValidate(batch.Status))
                {
                    return Problem(
                        StatusCodes.Status409Conflict,
                        $"Import batch in status '{batch.Status}' cannot be validated.");
                }

                if (!catalog.TryGet(batch.Kind, out var kind))
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, $"Unknown import kind '{batch.Kind}'.");
                }

                var mappingCheck = workflow.ValidateMapping(
                    kind,
                    ImportBatchJson.ReadColumns(batch.Summary),
                    ImportBatchJson.ReadStringMap(batch.Mapping));
                if (!mappingCheck.IsValid)
                {
                    return ValidationProblem(mappingCheck.Errors);
                }

                if (batch.RowCount <= ImportLimits.SyncValidateMaxRows)
                {
                    var outcome = await workflow.ValidateBatchAsync(batch, session.UserId.Value, cancellationToken);
                    return outcome.Status switch
                    {
                        ImportWriteStatus.Ok => Results.Ok(
                            await BuildDetailAsync(store, companyId, outcome.Batch!, cancellationToken)),
                        ImportWriteStatus.NotFound => Problem(
                            StatusCodes.Status404NotFound,
                            outcome.Message ?? "Import batch was not found."),
                        ImportWriteStatus.InvalidState => Problem(
                            StatusCodes.Status409Conflict,
                            outcome.Message ?? "Import batch cannot be validated."),
                        _ => ValidationProblem(outcome.Errors ?? new[] { outcome.Message ?? "Invalid mapping." }),
                    };
                }

                if (batch.JobId is { } activeJobId)
                {
                    var existing = await jobWorkflow.GetAsync(companyId, activeJobId, cancellationToken);
                    if (existing is not null &&
                        existing.JobType == ImportJobTypes.Validate &&
                        JobStatuses.IsActive(existing.Status))
                    {
                        return Results.Accepted(
                            $"/accounting/jobs/{existing.Id:D}",
                            new { batchId = batch.Id, jobId = existing.Id });
                    }
                }

                var enqueue = await jobWorkflow.EnqueueAsync(
                    new JobEnqueueDraft
                    {
                        CompanyId = companyId,
                        JobType = ImportJobTypes.Validate,
                        DisplayName = BuildDisplayName("Validate", kind, batch),
                        Payload = JsonSerializer.SerializeToElement(new { batchId = batch.Id }),
                        IdempotencyKey = $"import.validate:{batch.Id:D}:{Guid.NewGuid():N}",
                        CreatedByUserId = session.UserId.Value,
                    },
                    cancellationToken);
                if (enqueue.Status == JobEnqueueStatus.Invalid || enqueue.Job is null)
                {
                    return Problem(
                        StatusCodes.Status422UnprocessableEntity,
                        enqueue.Message ?? "Could not enqueue the validation job.");
                }

                await store.SetJobIdAsync(companyId, id, enqueue.Job.Id, cancellationToken);
                return Results.Accepted(
                    $"/accounting/jobs/{enqueue.Job.Id:D}",
                    new { batchId = batch.Id, jobId = enqueue.Job.Id, status = batch.Status });
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsManage);

        accounting.MapGet(
            "/imports/{id:guid}/errors.csv",
            async (
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var companyId = session.ActiveCompanyId.Value;
                var batch = await store.GetBatchAsync(companyId, id, cancellationToken);
                if (batch is null)
                {
                    return Problem(StatusCodes.Status404NotFound, "Import batch was not found in the active company.");
                }

                var rows = await store.ListRowsAsync(companyId, id, cancellationToken);
                var csv = ImportWorkflow.BuildErrorCsv(batch, rows);
                return Results.File(
                    new UTF8Encoding(false).GetBytes(csv),
                    "text/csv; charset=utf-8",
                    $"import-{batch.Id:N}-errors.csv");
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsView);

        accounting.MapPost(
            "/imports/{id:guid}/commit",
            async (
                Guid id,
                CommitImportRequest? request,
                HttpContext httpContext,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                ImportKindCatalog catalog,
                JobWorkflow jobWorkflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var idempotencyHeader = httpContext.Request.Headers["Idempotency-Key"].ToString().Trim();
                if (idempotencyHeader.Length > ImportLimits.MaxIdempotencyKeyLength)
                {
                    return Problem(
                        StatusCodes.Status422UnprocessableEntity,
                        $"Idempotency-Key must be at most {ImportLimits.MaxIdempotencyKeyLength} characters.");
                }

                var companyId = session.ActiveCompanyId.Value;
                var batch = await store.GetBatchAsync(companyId, id, cancellationToken);
                if (batch is null)
                {
                    return Problem(StatusCodes.Status404NotFound, "Import batch was not found in the active company.");
                }

                if (batch.Status == ImportBatchStatuses.Completed)
                {
                    return Results.Ok(await BuildDetailAsync(store, companyId, batch, cancellationToken));
                }

                if (batch.Status == ImportBatchStatuses.Committing)
                {
                    return Results.Accepted(
                        $"/accounting/imports/{batch.Id:D}",
                        await BuildDetailAsync(store, companyId, batch, cancellationToken));
                }

                if (batch.Status == ImportBatchStatuses.Cancelled)
                {
                    return Problem(StatusCodes.Status409Conflict, "Import batch is cancelled.");
                }

                if (batch.Status == ImportBatchStatuses.Uploaded)
                {
                    return Problem(
                        StatusCodes.Status409Conflict,
                        "Validate the import batch before committing.");
                }

                if (batch.Status is not (ImportBatchStatuses.Validated or ImportBatchStatuses.Failed))
                {
                    return Problem(
                        StatusCodes.Status409Conflict,
                        $"Import batch in status '{batch.Status}' cannot be committed.");
                }

                var skipInvalid = request?.SkipInvalid ?? false;
                if (!skipInvalid && batch.InvalidCount > 0)
                {
                    var errors = await store.ListErrorRowsAsync(
                        companyId,
                        id,
                        ImportLimits.ErrorSummaryRowCount,
                        cancellationToken);
                    return Results.Json(
                        new
                        {
                            message = $"Import batch has {batch.InvalidCount} invalid row(s). Fix them or commit with skipInvalid=true.",
                            invalidCount = batch.InvalidCount,
                            errors,
                        },
                        statusCode: StatusCodes.Status409Conflict);
                }

                if (!catalog.TryGet(batch.Kind, out var kind))
                {
                    return Problem(StatusCodes.Status422UnprocessableEntity, $"Unknown import kind '{batch.Kind}'.");
                }

                var transitioned = await store.TransitionToCommittingAsync(
                    companyId,
                    id,
                    session.UserId.Value,
                    skipInvalid,
                    cancellationToken);
                if (transitioned is null)
                {
                    var current = await store.GetBatchAsync(companyId, id, cancellationToken);
                    if (current is null)
                    {
                        return Problem(StatusCodes.Status404NotFound, "Import batch was not found in the active company.");
                    }

                    if (current.Status == ImportBatchStatuses.Committing)
                    {
                        return Results.Accepted(
                            $"/accounting/imports/{current.Id:D}",
                            await BuildDetailAsync(store, companyId, current, cancellationToken));
                    }

                    return Problem(
                        StatusCodes.Status409Conflict,
                        $"Import batch in status '{current.Status}' cannot be committed.");
                }

                var attempt = ReadCommitAttempt(transitioned.Summary);
                var idempotencyKey = $"import.commit:{transitioned.Id:D}:{attempt}";
                if (idempotencyHeader.Length > 0)
                {
                    var suffixLimit = ImportLimits.MaxIdempotencyKeyLength - idempotencyKey.Length - 1;
                    if (suffixLimit > 0)
                    {
                        var suffix = idempotencyHeader.Length <= suffixLimit
                            ? idempotencyHeader
                            : idempotencyHeader[..suffixLimit];
                        idempotencyKey = $"{idempotencyKey}:{suffix}";
                    }
                }

                JobEnqueueOutcome enqueue;
                try
                {
                    enqueue = await jobWorkflow.EnqueueAsync(
                        new JobEnqueueDraft
                        {
                            CompanyId = companyId,
                            JobType = ImportJobTypes.Commit,
                            DisplayName = BuildDisplayName("Import", kind, transitioned),
                            Payload = JsonSerializer.SerializeToElement(new { batchId = transitioned.Id }),
                            IdempotencyKey = idempotencyKey,
                            CreatedByUserId = session.UserId.Value,
                        },
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    var message = string.IsNullOrWhiteSpace(ex.Message) ? "Could not enqueue the import commit job." : ex.Message;
                    await TryMarkFailedAsync(store, companyId, id, message);
                    return Problem(StatusCodes.Status503ServiceUnavailable, message);
                }

                if (enqueue.Status == JobEnqueueStatus.Invalid || enqueue.Job is null)
                {
                    var message = enqueue.Message ?? "Could not enqueue the import commit job.";
                    await TryMarkFailedAsync(store, companyId, id, message);
                    return Problem(StatusCodes.Status422UnprocessableEntity, message);
                }

                var withJob = await store.SetJobIdAsync(companyId, id, enqueue.Job.Id, cancellationToken)
                    ?? transitioned;
                return Results.Accepted(
                    $"/accounting/imports/{withJob.Id:D}",
                    await BuildDetailAsync(store, companyId, withJob, cancellationToken));
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsManage);

        accounting.MapPost(
            "/imports/{id:guid}/cancel",
            async (
                Guid id,
                BusinessSessionContextAccessor sessionAccessor,
                IImportStore store,
                JobWorkflow jobWorkflow,
                CancellationToken cancellationToken) =>
            {
                if (!TryResolveSession(sessionAccessor, out var session, out var unauthorized))
                {
                    return unauthorized!;
                }

                var companyId = session.ActiveCompanyId.Value;
                var batch = await store.GetBatchAsync(companyId, id, cancellationToken);
                if (batch is null)
                {
                    return Problem(StatusCodes.Status404NotFound, "Import batch was not found in the active company.");
                }

                if (batch.Status == ImportBatchStatuses.Cancelled)
                {
                    return Results.Ok(await BuildDetailAsync(store, companyId, batch, cancellationToken));
                }

                if (batch.Status is ImportBatchStatuses.Completed or ImportBatchStatuses.Failed)
                {
                    return Problem(
                        StatusCodes.Status409Conflict,
                        $"Import batch in status '{batch.Status}' cannot be cancelled.");
                }

                if (ImportBatchStatuses.CanCancelDirect(batch.Status))
                {
                    var cancelled = await store.MarkCancelledAsync(
                        companyId,
                        id,
                        session.UserId.Value,
                        cancellationToken);
                    return cancelled is null
                        ? Problem(StatusCodes.Status409Conflict, "Import batch changed while it was being cancelled.")
                        : Results.Ok(await BuildDetailAsync(store, companyId, cancelled, cancellationToken));
                }

                // committing: cancel the job; a running handler stops after the
                // current row and flips the batch to cancelled itself.
                if (batch.JobId is { } jobId)
                {
                    var jobOutcome = await jobWorkflow.CancelAsync(
                        companyId,
                        jobId,
                        session.UserId.Value,
                        cancellationToken);
                    if (jobOutcome.Status == JobCancelStatus.CancelRequested)
                    {
                        return Results.Accepted(
                            $"/accounting/imports/{batch.Id:D}",
                            await BuildDetailAsync(store, companyId, batch, cancellationToken));
                    }
                }

                var refreshed = await store.GetBatchAsync(companyId, id, cancellationToken) ?? batch;
                if (refreshed.Status == ImportBatchStatuses.Cancelled)
                {
                    return Results.Ok(await BuildDetailAsync(store, companyId, refreshed, cancellationToken));
                }

                if (refreshed.Status == ImportBatchStatuses.Completed)
                {
                    return Problem(StatusCodes.Status409Conflict, "Import batch is already completed.");
                }

                if (refreshed.Status == ImportBatchStatuses.Committing)
                {
                    var cancelled = await store.MarkCancelledAsync(
                        companyId,
                        id,
                        session.UserId.Value,
                        cancellationToken);
                    refreshed = cancelled ?? refreshed;
                }

                return Results.Ok(await BuildDetailAsync(store, companyId, refreshed, cancellationToken));
            }).RequireGrantedPermission(CompanyMembershipPermissionCatalog.SettingsImportsManage);

        return accounting;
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

    private static IResult Problem(int status, string message) =>
        Results.Json(new { message }, statusCode: status);

    private static IResult ValidationProblem(IReadOnlyList<string> errors) =>
        Results.Json(
            new { message = errors.FirstOrDefault() ?? "Invalid import request.", errors },
            statusCode: StatusCodes.Status422UnprocessableEntity);

    private static Dictionary<string, string> ConvertMapping(Dictionary<string, string?>? mapping)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mapping is null)
        {
            return result;
        }

        foreach (var (column, field) in mapping)
        {
            if (!string.IsNullOrWhiteSpace(column) && !string.IsNullOrWhiteSpace(field))
            {
                result[column] = field.Trim();
            }
        }

        return result;
    }

    private static int ReadCommitAttempt(JsonElement summary)
    {
        if (summary.ValueKind == JsonValueKind.Object &&
            summary.TryGetProperty("commitAttempt", out var value) &&
            value.TryGetInt32(out var attempt))
        {
            return attempt;
        }

        return 0;
    }

    private static string BuildDisplayName(string prefix, IImportKind kind, ImportBatchRecord batch)
    {
        var label = $"{prefix} {kind.DisplayName.ToLowerInvariant()} - {batch.FileName}";
        return label.Length <= 200 ? label : label[..200];
    }

    private static async Task TryMarkFailedAsync(IImportStore store, string companyId, Guid batchId, string message)
    {
        try
        {
            await store.MarkFailedAsync(companyId, batchId, message, CancellationToken.None);
        }
        catch
        {
            // Best-effort cleanup after a failed enqueue.
        }
    }

    private static string NormalizeFileName(string? fileName)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? "upload.csv" : Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "upload.csv";
        }

        return name.Length <= ImportLimits.MaxFileNameLength
            ? name
            : name[..ImportLimits.MaxFileNameLength];
    }

    private static async Task<byte[]?> ReadLimitedAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ImportKindSummary ToKindSummary(IImportKind kind) => new(
        kind.Kind,
        kind.DisplayName,
        kind.EntityLabel,
        kind.BusinessKeyFields,
        kind.Fields.Select(field => new ImportFieldSummary(
            field.Key,
            field.Label,
            field.Required,
            field.MaxLength,
            field.Format,
            field.HelpText)).ToArray());

    private static ImportBatchSummary ToSummary(ImportBatchRecord record) => new(
        record.Id,
        record.Kind,
        record.Status,
        record.FileName,
        record.RowCount,
        record.ValidCount,
        record.InvalidCount,
        record.ImportedCount,
        record.SkippedCount,
        ImportBatchJson.ReadStringMap(record.Mapping),
        record.JobId,
        record.CreatedByUserId,
        record.CreatedAt,
        record.ValidatedAt,
        record.CompletedAt,
        record.Summary);

    private static async Task<ImportBatchDetailResponse> BuildDetailAsync(
        IImportStore store,
        string companyId,
        ImportBatchRecord batch,
        CancellationToken cancellationToken)
    {
        var preview = await store.ListPreviewRowsAsync(
            companyId,
            batch.Id,
            ImportLimits.PreviewRowCount,
            cancellationToken);
        var errors = await store.ListErrorRowsAsync(
            companyId,
            batch.Id,
            ImportLimits.ErrorSummaryRowCount,
            cancellationToken);

        return new ImportBatchDetailResponse(
            batch.Id,
            batch.Kind,
            batch.Status,
            batch.FileName,
            batch.RowCount,
            batch.ValidCount,
            batch.InvalidCount,
            batch.ImportedCount,
            batch.SkippedCount,
            ImportBatchJson.ReadStringMap(batch.Mapping),
            batch.Summary,
            batch.JobId,
            batch.CreatedByUserId,
            batch.CreatedAt,
            batch.ValidatedAt,
            batch.CompletedAt,
            ImportBatchJson.ReadColumns(batch.Summary),
            preview,
            errors);
    }

    internal sealed record CommitImportRequest(bool? SkipInvalid);

    internal sealed record ImportFieldSummary(
        string Key,
        string Label,
        bool Required,
        int MaxLength,
        string Format,
        string? HelpText);

    internal sealed record ImportKindSummary(
        string Kind,
        string DisplayName,
        string EntityLabel,
        IReadOnlyList<string> BusinessKeyFields,
        IReadOnlyList<ImportFieldSummary> Fields);

    internal sealed record ImportBatchSummary(
        Guid Id,
        string Kind,
        string Status,
        string FileName,
        int RowCount,
        int ValidCount,
        int InvalidCount,
        int ImportedCount,
        int SkippedCount,
        IReadOnlyDictionary<string, string> Mapping,
        Guid? JobId,
        string? CreatedByUserId,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ValidatedAt,
        DateTimeOffset? CompletedAt,
        JsonElement Summary);

    internal sealed record ImportBatchDetailResponse(
        Guid Id,
        string Kind,
        string Status,
        string FileName,
        int RowCount,
        int ValidCount,
        int InvalidCount,
        int ImportedCount,
        int SkippedCount,
        IReadOnlyDictionary<string, string> Mapping,
        JsonElement Summary,
        Guid? JobId,
        string? CreatedByUserId,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ValidatedAt,
        DateTimeOffset? CompletedAt,
        IReadOnlyList<string> Columns,
        IReadOnlyList<ImportRowRecord> Rows,
        IReadOnlyList<ImportBatchErrorRow> Errors);
}

using System.Net.Http.Headers;
using System.Text.Json;
using Citus.Accounting.Application.Abstractions;
using Citus.Accounting.Application.CustomFields;
using Citus.Accounting.Application.Repositories;
using Citus.Modules.UnitySearch.Application.Contracts;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.ApiKeys;
using Citus.Platform.Core.Jobs;
using Citus.Platform.Core.Runtime;
using Citus.Ui.Shared.Business;
using PlatformJobStatuses = Citus.Platform.Core.Jobs.JobStatuses;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Modules.Company.MultiCurrency;
using SharedKernel.Company;
using SharedKernel.Identity;
using SharedKernel.Persistence;

namespace Citus.Accounting.Api.Tests.Infrastructure;

/// <summary>
/// Boots the real Accounting.Api host with every <c>/api/v1</c> collaborator
/// (API key store, customer store, job store, custom-field store, currency
/// governance, search projection, customer audit writer and runtime state)
/// swapped for an in-memory recording fake. Used by the P2.3 contract tests
/// to verify authentication, scope enforcement, tenant scoping, write gates,
/// RFC 7807 errors and the generated OpenAPI document without PostgreSQL.
/// </summary>
public sealed class ApiV1TestHarness : IDisposable
{
    public const string CompanyAId = "C000001";
    public const string CompanyAStatus = "active";
    public const string CompanyBId = "C000002";
    public const string CompanyCId = "C000003";

    private readonly WebApplicationFactory<global::Program> _factory;

    public ApiV1TestHarness()
    {
        _factory = new AccountingApiApplicationFactory()
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IApiKeyStore>();
                services.AddSingleton<IApiKeyStore>(ApiKeys);
                services.RemoveAll<ICustomerStore>();
                services.AddSingleton<ICustomerStore>(Customers);
                services.RemoveAll<IJobStore>();
                services.AddSingleton<IJobStore>(Jobs);
                services.RemoveAll<ICustomFieldStore>();
                services.AddSingleton<ICustomFieldStore>(CustomFields);
                services.RemoveAll<ICompanyCurrencyGovernanceWorkflow>();
                services.AddSingleton<ICompanyCurrencyGovernanceWorkflow>(Currency);
                services.RemoveAll<IUnitySearchProjectionStore>();
                services.AddSingleton<IUnitySearchProjectionStore>(Projection);
                services.RemoveAll<ICustomerAuditWriter>();
                services.AddSingleton<ICustomerAuditWriter>(Audit);
                services.RemoveAll<IPlatformRuntimeStateRepository>();
                services.AddSingleton<IPlatformRuntimeStateRepository>(RuntimeState);
            }));
    }

    public FakeApiKeyStore ApiKeys { get; } = new();

    public FakeCustomerStore Customers { get; } = new();

    public FakeJobStore Jobs { get; } = new();

    public FakeCustomFieldStore CustomFields { get; } = new();

    public FakeCurrencyGovernance Currency { get; } = new();

    public FakeUnitySearchProjectionStore Projection { get; } = new();

    public RecordingCustomerAuditWriter Audit { get; } = new();

    public FakePlatformRuntimeStateRepository RuntimeState { get; } = new();

    public HttpClient CreateAnonymousClient() => _factory.CreateClient();

    public HttpClient CreateBearerClient(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public HttpClient CreateHeaderClient(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", token);
        return client;
    }

    /// <summary>Registers a key owned by company A (active, all scopes by default).</summary>
    public PlatformApiKeyRecord AddCompanyAKey(
        string token,
        IReadOnlyList<string>? scopes = null,
        DateTimeOffset? expiresAt = null,
        bool revoked = false) =>
        ApiKeys.AddKey(
            token,
            CompanyAId,
            "Alpha Trading",
            "ALP001",
            CompanyAStatus,
            scopes,
            expiresAt: expiresAt,
            revokedAt: revoked ? DateTimeOffset.UtcNow.AddMinutes(-5) : null);

    public void Dispose() => _factory.Dispose();
}

public sealed class FakeApiKeyStore : IApiKeyStore
{
    private readonly Dictionary<string, PlatformApiKeyAuthRecord> _byHash = new(StringComparer.Ordinal);
    private readonly List<(Guid KeyId, DateTimeOffset Now)> _touched = new();

    public IReadOnlyList<(Guid KeyId, DateTimeOffset Now)> Touched => _touched;

    public PlatformApiKeyRecord AddKey(
        string token,
        string companyId,
        string companyName,
        string companyCode,
        string companyStatus,
        IReadOnlyList<string>? scopes = null,
        string? name = null,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? revokedAt = null)
    {
        var parts = token.Split('_', 3);
        var record = new PlatformApiKeyRecord(
            Guid.NewGuid(),
            companyId,
            name ?? "Contract test key",
            parts.Length > 1 ? parts[1] : "00000000",
            scopes ?? ApiKeyScopes.All,
            "U000001",
            new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero),
            null,
            expiresAt,
            revokedAt,
            revokedAt is null ? null : "U000001");
        _byHash[ApiKeyToken.Hash(token)] = new PlatformApiKeyAuthRecord(
            record,
            companyName,
            companyCode,
            companyStatus);
        return record;
    }

    public Task<PlatformApiKeyRecord> CreateAsync(
        PlatformApiKeyCreateRequest request,
        CancellationToken cancellationToken)
    {
        var record = new PlatformApiKeyRecord(
            Guid.NewGuid(),
            request.CompanyId,
            request.Name,
            request.KeyPrefix,
            request.Scopes,
            request.CreatedByUserId,
            DateTimeOffset.UtcNow,
            null,
            request.ExpiresAt,
            null,
            null);
        _byHash[request.KeyHash] = new PlatformApiKeyAuthRecord(record, "Alpha Trading", "ALP001", "active");
        return Task.FromResult(record);
    }

    public Task<IReadOnlyList<PlatformApiKeyRecord>> ListAsync(string companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PlatformApiKeyRecord>>(
            _byHash.Values
                .Select(entry => entry.Key)
                .Where(key => string.Equals(key.CompanyId, companyId, StringComparison.Ordinal))
                .ToArray());

    public Task<PlatformApiKeyRecord?> GetAsync(string companyId, Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(
            _byHash.Values
                .Select(entry => entry.Key)
                .FirstOrDefault(key => string.Equals(key.CompanyId, companyId, StringComparison.Ordinal) && key.Id == id));

    public Task<ApiKeyRevokeOutcome> RevokeAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        foreach (var (hash, auth) in _byHash.ToArray())
        {
            if (!string.Equals(auth.Key.CompanyId, companyId, StringComparison.Ordinal) || auth.Key.Id != id)
            {
                continue;
            }

            if (auth.Key.RevokedAt is not null)
            {
                return Task.FromResult(new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.AlreadyRevoked, auth.Key));
            }

            var revoked = auth.Key with
            {
                RevokedAt = DateTimeOffset.UtcNow,
                RevokedByUserId = actorUserId,
            };
            _byHash[hash] = auth with { Key = revoked };
            return Task.FromResult(new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.Revoked, revoked));
        }

        return Task.FromResult(new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.NotFound, null));
    }

    public Task<PlatformApiKeyAuthRecord?> FindByHashAsync(string keyHash, CancellationToken cancellationToken) =>
        Task.FromResult(_byHash.TryGetValue(keyHash, out var auth) ? auth : null);

    public Task TouchLastUsedAsync(Guid keyId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _touched.Add((keyId, now));
        return Task.CompletedTask;
    }
}

public sealed class FakeCustomerStore : ICustomerStore
{
    private readonly List<CustomerRecord> _rows = new();

    public IReadOnlyList<CustomerRecord> Rows => _rows;

    public CustomerRecord Seed(string companyId, string displayName, string currencyCode = "USD")
    {
        var now = new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);
        var sequence = _rows.Count + 1;
        var record = new CustomerRecord(
            Guid.NewGuid(),
            CompanyId.Parse(companyId),
            $"ENT-{sequence:D6}",
            $"CUS-{sequence:D6}",
            displayName,
            currencyCode,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            true,
            now,
            now);
        _rows.Add(record);
        return record;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<CustomerRecord>> ListAsync(
        CompanyId companyId,
        bool includeInactive,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CustomerRecord>>(
            _rows.Where(row => row.CompanyId == companyId && (includeInactive || row.IsActive)).ToArray());

    public Task<PagedResult<CustomerRecord>> ListPageAsync(
        CompanyId companyId,
        bool includeInactive,
        string? query,
        string? sort,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        IEnumerable<CustomerRecord> filtered = _rows.Where(row => row.CompanyId == companyId && (includeInactive || row.IsActive));
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim();
            filtered = filtered.Where(row =>
                row.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (row.CustomerNumber?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (row.Email?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        var ordered = filtered
            .OrderBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Id)
            .ToArray();
        var items = ordered.Skip(Math.Max(0, offset)).Take(Math.Max(0, limit)).ToArray();
        return Task.FromResult(new PagedResult<CustomerRecord>(items, ordered.Length));
    }

    public Task<CustomerRecord?> GetByIdAsync(CompanyId companyId, Guid customerId, CancellationToken cancellationToken) =>
        Task.FromResult(_rows.FirstOrDefault(row => row.CompanyId == companyId && row.Id == customerId));

    public Task<CustomerRecord> CreateAsync(
        CompanyId companyId,
        CustomerUpsertRequest request,
        CancellationToken cancellationToken)
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var sequence = _rows.Count + 1;
        var created = new CustomerRecord(
            Guid.NewGuid(),
            companyId,
            $"ENT-{sequence:D6}",
            $"CUS-{sequence:D6}",
            request.DisplayName.Trim(),
            request.DefaultCurrencyCode.Trim().ToUpperInvariant(),
            request.Email,
            request.Phone,
            request.AddressLine,
            request.City,
            request.ProvinceState,
            request.PostalCode,
            request.Country,
            request.TaxId,
            request.Notes,
            request.PaymentTermId,
            true,
            now,
            now);
        _rows.Add(created);
        return Task.FromResult(created);
    }

    public Task<CustomerRecord?> UpdateAsync(
        CompanyId companyId,
        Guid customerId,
        CustomerUpsertRequest request,
        CancellationToken cancellationToken) => Task.FromResult<CustomerRecord?>(null);

    public Task<IReadOnlyList<CustomerShippingAddressRecord>> ListShippingAddressHistoryAsync(
        CompanyId companyId,
        Guid customerId,
        int limit,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CustomerShippingAddressRecord>>(Array.Empty<CustomerShippingAddressRecord>());
}

public sealed class FakeJobStore : IJobStore
{
    private readonly List<PlatformJobRecord> _jobs = new();
    private readonly Dictionary<Guid, List<PlatformJobEventRecord>> _events = new();

    public PlatformJobRecord SeedJob(string companyId, string status = PlatformJobStatuses.Queued, string jobType = "import.commit")
    {
        var now = DateTimeOffset.UtcNow;
        var record = new PlatformJobRecord(
            Guid.NewGuid(),
            companyId,
            jobType,
            "Import customers",
            status,
            status == PlatformJobStatuses.Succeeded ? 100 : 0,
            JsonSerializer.SerializeToElement(new { }),
            null,
            status == PlatformJobStatuses.Failed ? "failed on purpose" : null,
            1,
            3,
            null,
            100,
            now,
            false,
            null,
            "U000001",
            now,
            null,
            null);
        _jobs.Add(record);
        return record;
    }

    public void SeedEvent(PlatformJobRecord job, string message, string level = "info")
    {
        if (!_events.TryGetValue(job.Id, out var list))
        {
            list = new List<PlatformJobEventRecord>();
            _events[job.Id] = list;
        }

        list.Add(new PlatformJobEventRecord(
            list.Count + 1,
            job.Id,
            job.CompanyId,
            level,
            message,
            JsonSerializer.SerializeToElement(new { }),
            DateTimeOffset.UtcNow));
    }

    public Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<PlatformJobRecord?> GetAsync(string companyId, Guid jobId, CancellationToken cancellationToken) =>
        Task.FromResult(_jobs.FirstOrDefault(job =>
            string.Equals(job.CompanyId, companyId, StringComparison.Ordinal) && job.Id == jobId));

    public Task<JobPage> ListAsync(string companyId, JobListFilter filter, CancellationToken cancellationToken)
    {
        var matching = _jobs
            .Where(job => string.Equals(job.CompanyId, companyId, StringComparison.Ordinal))
            .Where(job => filter.Status is null || string.Equals(job.Status, filter.Status, StringComparison.Ordinal))
            .OrderByDescending(job => job.CreatedAt)
            .ToArray();
        var items = matching.Skip(filter.Offset).Take(filter.Limit).ToArray();
        return Task.FromResult(new JobPage(items, matching.Length));
    }

    public Task<IReadOnlyList<PlatformJobEventRecord>?> ListEventsAsync(
        string companyId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        var job = _jobs.FirstOrDefault(candidate =>
            string.Equals(candidate.CompanyId, companyId, StringComparison.Ordinal) && candidate.Id == jobId);
        if (job is null)
        {
            return Task.FromResult<IReadOnlyList<PlatformJobEventRecord>?>(null);
        }

        return Task.FromResult<IReadOnlyList<PlatformJobEventRecord>?>(
            _events.TryGetValue(jobId, out var list) ? list.ToArray() : Array.Empty<PlatformJobEventRecord>());
    }

    public Task<JobCancelOutcome> RequestCancelAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken)
    {
        var index = _jobs.FindIndex(job =>
            string.Equals(job.CompanyId, companyId, StringComparison.Ordinal) && job.Id == jobId);
        if (index < 0)
        {
            return Task.FromResult(new JobCancelOutcome(JobCancelStatus.NotFound, null, "Job was not found."));
        }

        var job = _jobs[index];
        if (job.Status == PlatformJobStatuses.Queued)
        {
            var cancelled = job with { Status = PlatformJobStatuses.Cancelled, CompletedAt = DateTimeOffset.UtcNow };
            _jobs[index] = cancelled;
            return Task.FromResult(new JobCancelOutcome(JobCancelStatus.Cancelled, cancelled, null, true));
        }

        if (job.Status == PlatformJobStatuses.Running)
        {
            var requested = job with { CancelRequested = true };
            _jobs[index] = requested;
            return Task.FromResult(new JobCancelOutcome(JobCancelStatus.CancelRequested, requested, null, true));
        }

        return Task.FromResult(new JobCancelOutcome(JobCancelStatus.NotCancellable, job, "Job already finished."));
    }

    public Task<JobRetryOutcome> RequestRetryAsync(
        string companyId,
        Guid jobId,
        string? actorUserId,
        CancellationToken cancellationToken) =>
        Task.FromResult(new JobRetryOutcome(JobRetryStatus.NotRetryable, null, "Not retryable."));
}

public sealed class FakeCustomFieldStore : ICustomFieldStore
{
    private readonly List<CustomFieldDefinitionRecord> _definitions = new();
    private readonly Dictionary<(string EntityName, Guid EntityId), IReadOnlyDictionary<string, JsonElement>> _values = new();

    public CustomFieldDefinitionRecord AddDefinition(
        string companyId,
        string fieldKey,
        string label = "Tier",
        string? readPermission = null,
        string? writePermission = null,
        bool isActive = true,
        int displayOrder = 0)
    {
        var now = new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero);
        var record = new CustomFieldDefinitionRecord(
            Guid.NewGuid(),
            companyId,
            CustomFieldEntityCatalog.Customers,
            fieldKey,
            label,
            CustomFieldTypes.Text,
            Array.Empty<Citus.Accounting.Application.CustomFields.CustomFieldOption>(),
            new CustomFieldValidationRules(),
            readPermission,
            writePermission,
            displayOrder,
            isActive,
            now,
            "U000001",
            now,
            "U000001");
        _definitions.Add(record);
        return record;
    }

    public void SetValue(string entityName, Guid entityId, string fieldKey, JsonElement value)
    {
        var existing = _values.TryGetValue((entityName, entityId), out var current)
            ? new Dictionary<string, JsonElement>(current, StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        existing[fieldKey] = value;
        _values[(entityName, entityId)] = existing;
    }

    public Task<IReadOnlyList<CustomFieldDefinitionRecord>> ListDefinitionsAsync(
        CompanyId companyId,
        string? entityName,
        bool includeInactive,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CustomFieldDefinitionRecord>>(
            _definitions
                .Where(definition => string.Equals(definition.CompanyId, companyId.Value, StringComparison.Ordinal))
                .Where(definition => entityName is null || string.Equals(definition.EntityName, entityName, StringComparison.Ordinal))
                .Where(definition => includeInactive || definition.IsActive)
                .ToArray());

    public Task<CustomFieldValueSnapshot> GetValuesAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        CancellationToken cancellationToken) =>
        Task.FromResult(
            _values.TryGetValue((entityName, entityId), out var values)
                ? new CustomFieldValueSnapshot(values, null, null)
                : new CustomFieldValueSnapshot(new Dictionary<string, JsonElement>(), null, null));

    public Task<CustomFieldDefinitionRecord?> GetDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken) =>
        Task.FromResult(_definitions.FirstOrDefault(definition =>
            string.Equals(definition.CompanyId, companyId.Value, StringComparison.Ordinal) && definition.Id == id));

    public Task<CustomFieldDefinitionRecord> CreateDefinitionAsync(
        CompanyId companyId,
        CustomFieldDefinitionDraft draft,
        string? userId,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CustomFieldDefinitionRecord?> UpdateDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CustomFieldDefinitionDraft draft,
        string? userId,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CustomFieldDefinitionRecord?> SetDefinitionActiveAsync(
        CompanyId companyId,
        Guid id,
        bool isActive,
        string? userId,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CustomFieldDeleteOutcome> DeleteDefinitionAsync(
        CompanyId companyId,
        Guid id,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<CustomFieldValueSnapshot> SaveValuesAsync(
        CompanyId companyId,
        string entityName,
        Guid entityId,
        IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlyDictionary<string, JsonElement> auditBefore,
        IReadOnlyDictionary<string, JsonElement> auditAfter,
        string? actorUserId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
}

public sealed class FakeCurrencyGovernance : ICompanyCurrencyGovernanceWorkflow
{
    private readonly List<(string CompanyId, string CurrencyCode)> _enabled = new();

    public IReadOnlyList<(string CompanyId, string CurrencyCode)> Enabled => _enabled;

    public Task<CompanyCurrencyProfile> GetProfileAsync(CompanyId companyId, CancellationToken cancellationToken) =>
        Task.FromResult(Profile(companyId, "USD"));

    public Task<CompanyCurrencyGovernanceResult> EnableCurrencyAsync(
        CompanyId companyId,
        string currencyCode,
        UserId userId,
        CancellationToken cancellationToken)
    {
        _enabled.Add((companyId.Value, currencyCode));
        return Task.FromResult(new CompanyCurrencyGovernanceResult(
            Profile(companyId, currencyCode),
            Array.Empty<ProvisionedControlAccount>()));
    }

    private static CompanyCurrencyProfile Profile(CompanyId companyId, string baseCurrencyCode) => new(
        companyId,
        "Alpha Trading",
        baseCurrencyCode,
        false,
        new[] { new CompanyCurrencyOption(baseCurrencyCode, baseCurrencyCode, true, true) });
}

public sealed class FakeUnitySearchProjectionStore : IUnitySearchProjectionStore
{
    private readonly List<string> _invalidated = new();

    public IReadOnlyList<string> Invalidated => _invalidated;

    public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task EnsureProjectionFreshAsync(CompanyId companyId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task InvalidateAsync(CompanyId companyId, CancellationToken cancellationToken)
    {
        _invalidated.Add(companyId.Value);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<(string EntityType, Guid SourceId), SearchDocumentDisplay>> GetDisplayNamesAsync(
        CompanyId companyId,
        IReadOnlyCollection<(string EntityType, Guid SourceId)> keys,
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<(string EntityType, Guid SourceId), SearchDocumentDisplay>>(
            new Dictionary<(string EntityType, Guid SourceId), SearchDocumentDisplay>());
}

public sealed class RecordingCustomerAuditWriter : ICustomerAuditWriter
{
    private readonly List<(CompanyId CompanyId, CustomerAuditActor Actor, CustomerRecord Customer)> _written = new();

    public IReadOnlyList<(CompanyId CompanyId, CustomerAuditActor Actor, CustomerRecord Customer)> Written => _written;

    public Task WriteCreatedAsync(
        CompanyId companyId,
        CustomerAuditActor actor,
        CustomerRecord customer,
        CancellationToken cancellationToken)
    {
        _written.Add((companyId, actor, customer));
        return Task.CompletedTask;
    }
}

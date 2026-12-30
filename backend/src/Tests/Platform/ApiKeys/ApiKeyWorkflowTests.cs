using Citus.Platform.Core.ApiKeys;

namespace Tests.Platform.ApiKeys;

public sealed class ApiKeyWorkflowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Create_generates_token_and_persists_only_hash_and_prefix()
    {
        var store = new FakeApiKeyStore();
        var workflow = new ApiKeyWorkflow(store, new FixedTimeProvider(Now));

        var outcome = await workflow.CreateAsync(
            "C000001",
            " U000001 ",
            new ApiKeyCreateDraft("  Reporting key ", [" jobs:read ", "customers:READ", "jobs:read"], Now.AddDays(30)),
            CancellationToken.None);

        Assert.Equal(ApiKeyCreateStatus.Ok, outcome.Status);
        Assert.NotNull(outcome.Key);
        Assert.NotNull(outcome.Token);
        Assert.True(ApiKeyToken.LooksLikeToken(outcome.Token));
        Assert.Equal(outcome.Token!.Split('_')[1], outcome.Key!.KeyPrefix);
        Assert.Equal("Reporting key", outcome.Key.Name);
        Assert.Equal(new[] { "customers:read", "jobs:read" }, outcome.Key.Scopes.ToArray());
        Assert.Equal("U000001", outcome.Key.CreatedByUserId);

        var request = Assert.Single(store.CreateRequests);
        Assert.Equal(ApiKeyToken.Hash(outcome.Token), request.KeyHash);
        Assert.Equal(64, request.KeyHash.Length);
        Assert.NotEqual(outcome.Token, request.KeyHash);
        Assert.Equal(outcome.Key.KeyPrefix, request.KeyPrefix);
        Assert.DoesNotContain(outcome.Token, request.KeyHash);
    }

    [Fact]
    public async Task Create_allows_empty_scopes_and_no_expiry()
    {
        var store = new FakeApiKeyStore();
        var workflow = new ApiKeyWorkflow(store, new FixedTimeProvider(Now));

        var outcome = await workflow.CreateAsync(
            "C000001",
            null,
            new ApiKeyCreateDraft("Me only", null, null),
            CancellationToken.None);

        Assert.Equal(ApiKeyCreateStatus.Ok, outcome.Status);
        Assert.Empty(outcome.Key!.Scopes);
        Assert.Null(outcome.Key.ExpiresAt);
        Assert.Null(outcome.Key.CreatedByUserId);
    }

    [Theory]
    [InlineData("", "API key name is required.")]
    [InlineData("   ", "API key name is required.")]
    public async Task Create_rejects_blank_name(string name, string expected)
    {
        var store = new FakeApiKeyStore();
        var workflow = new ApiKeyWorkflow(store, new FixedTimeProvider(Now));

        var outcome = await workflow.CreateAsync(
            "C000001",
            "U000001",
            new ApiKeyCreateDraft(name, ["jobs:read"], null),
            CancellationToken.None);

        Assert.Equal(ApiKeyCreateStatus.Invalid, outcome.Status);
        Assert.Contains(expected, outcome.Message);
        Assert.Null(outcome.Token);
        Assert.Empty(store.CreateRequests);
    }

    [Fact]
    public async Task Create_rejects_long_name_unknown_scope_and_past_expiry()
    {
        var store = new FakeApiKeyStore();
        var workflow = new ApiKeyWorkflow(store, new FixedTimeProvider(Now));

        var longName = await workflow.CreateAsync(
            "C000001",
            "U000001",
            new ApiKeyCreateDraft(new string('a', ApiKeyWorkflow.MaxNameLength + 1), ["jobs:read"], null),
            CancellationToken.None);
        Assert.Equal(ApiKeyCreateStatus.Invalid, longName.Status);
        Assert.Contains("at most", longName.Message);

        var badScope = await workflow.CreateAsync(
            "C000001",
            "U000001",
            new ApiKeyCreateDraft("Key", ["invoices:read"], null),
            CancellationToken.None);
        Assert.Equal(ApiKeyCreateStatus.Invalid, badScope.Status);
        Assert.Contains("invoices:read", badScope.Message);

        var pastExpiry = await workflow.CreateAsync(
            "C000001",
            "U000001",
            new ApiKeyCreateDraft("Key", ["jobs:read"], Now),
            CancellationToken.None);
        Assert.Equal(ApiKeyCreateStatus.Invalid, pastExpiry.Status);
        Assert.Contains("future", pastExpiry.Message);

        Assert.Empty(store.CreateRequests);
    }

    [Fact]
    public async Task Create_requires_draft_and_company()
    {
        var store = new FakeApiKeyStore();
        var workflow = new ApiKeyWorkflow(store, new FixedTimeProvider(Now));

        var missingDraft = await workflow.CreateAsync("C000001", "U000001", null, CancellationToken.None);
        Assert.Equal(ApiKeyCreateStatus.Invalid, missingDraft.Status);

        var missingCompany = await workflow.CreateAsync(" ", "U000001", new ApiKeyCreateDraft("Key", null, null), CancellationToken.None);
        Assert.Equal(ApiKeyCreateStatus.Invalid, missingCompany.Status);
    }

    [Fact]
    public async Task List_and_get_delegate_to_company_scoped_store()
    {
        var store = new FakeApiKeyStore();
        var existing = store.Seed("C000001", "Key");
        var workflow = new ApiKeyWorkflow(store, new FixedTimeProvider(Now));

        var list = await workflow.ListAsync("C000001", CancellationToken.None);
        Assert.Single(list);
        Assert.Equal(existing.Id, list[0].Id);

        var found = await workflow.GetAsync("C000001", existing.Id, CancellationToken.None);
        Assert.Equal(existing.Id, found!.Id);
        Assert.Null(await workflow.GetAsync("C000002", existing.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Revoke_trims_actor_and_returns_store_outcome()
    {
        var store = new FakeApiKeyStore();
        var existing = store.Seed("C000001", "Key");
        var workflow = new ApiKeyWorkflow(store, new FixedTimeProvider(Now));

        var first = await workflow.RevokeAsync("C000001", existing.Id, " U000001 ", CancellationToken.None);
        Assert.Equal(ApiKeyRevokeStatus.Revoked, first.Status);
        Assert.Equal("U000001", store.LastRevokeActor);

        var second = await workflow.RevokeAsync("C000001", existing.Id, "U000001", CancellationToken.None);
        Assert.Equal(ApiKeyRevokeStatus.AlreadyRevoked, second.Status);

        var missing = await workflow.RevokeAsync("C000002", existing.Id, "U000001", CancellationToken.None);
        Assert.Equal(ApiKeyRevokeStatus.NotFound, missing.Status);
        Assert.Null(missing.Key);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeApiKeyStore : IApiKeyStore
    {
        private readonly List<PlatformApiKeyRecord> _rows = new();

        public List<PlatformApiKeyCreateRequest> CreateRequests { get; } = new();

        public string? LastRevokeActor { get; private set; }

        public PlatformApiKeyRecord Seed(string companyId, string name)
        {
            var record = new PlatformApiKeyRecord(
                Guid.NewGuid(),
                companyId,
                name,
                "abcdefgh",
                ["jobs:read"],
                "U000001",
                Now,
                null,
                null,
                null,
                null);
            _rows.Add(record);
            return record;
        }

        public Task<PlatformApiKeyRecord> CreateAsync(
            PlatformApiKeyCreateRequest request,
            CancellationToken cancellationToken)
        {
            CreateRequests.Add(request);
            var record = new PlatformApiKeyRecord(
                Guid.NewGuid(),
                request.CompanyId,
                request.Name,
                request.KeyPrefix,
                request.Scopes,
                request.CreatedByUserId,
                Now,
                null,
                request.ExpiresAt,
                null,
                null);
            _rows.Add(record);
            return Task.FromResult(record);
        }

        public Task<IReadOnlyList<PlatformApiKeyRecord>> ListAsync(string companyId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PlatformApiKeyRecord>>(
                _rows.Where(row => row.CompanyId == companyId).ToArray());

        public Task<PlatformApiKeyRecord?> GetAsync(string companyId, Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(_rows.FirstOrDefault(row => row.CompanyId == companyId && row.Id == id));

        public Task<ApiKeyRevokeOutcome> RevokeAsync(
            string companyId,
            Guid id,
            string? actorUserId,
            CancellationToken cancellationToken)
        {
            LastRevokeActor = actorUserId;
            var index = _rows.FindIndex(row => row.CompanyId == companyId && row.Id == id);
            if (index < 0)
            {
                return Task.FromResult(new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.NotFound, null));
            }

            var row = _rows[index];
            if (row.RevokedAt is not null)
            {
                return Task.FromResult(new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.AlreadyRevoked, row));
            }

            var revoked = row with { RevokedAt = Now, RevokedByUserId = actorUserId };
            _rows[index] = revoked;
            return Task.FromResult(new ApiKeyRevokeOutcome(ApiKeyRevokeStatus.Revoked, revoked));
        }

        public Task<PlatformApiKeyAuthRecord?> FindByHashAsync(string keyHash, CancellationToken cancellationToken) =>
            Task.FromResult<PlatformApiKeyAuthRecord?>(null);

        public Task TouchLastUsedAsync(Guid keyId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}

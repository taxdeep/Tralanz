namespace Citus.Platform.Core.ApiKeys;

public enum ApiKeyCreateStatus
{
    Ok,
    Invalid,
}

public sealed record ApiKeyCreateDraft(string? Name, IReadOnlyList<string>? Scopes, DateTimeOffset? ExpiresAt);

public sealed record ApiKeyCreateOutcome(
    ApiKeyCreateStatus Status,
    PlatformApiKeyRecord? Key,
    string? Token,
    string? Message);

/// <summary>
/// API-facing validation + token generation for <c>/accounting/platform/api-keys</c>.
/// The plaintext token is produced here and only leaves via
/// <see cref="ApiKeyCreateOutcome.Token"/> on creation.
/// </summary>
public sealed class ApiKeyWorkflow
{
    public const int MaxNameLength = 120;

    private readonly IApiKeyStore _store;
    private readonly TimeProvider _timeProvider;

    public ApiKeyWorkflow(IApiKeyStore store, TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ApiKeyCreateOutcome> CreateAsync(
        string companyId,
        string? actorUserId,
        ApiKeyCreateDraft? draft,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(companyId))
        {
            return Invalid("A company context is required.");
        }

        if (draft is null)
        {
            return Invalid("API key request is required.");
        }

        var name = (draft.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return Invalid("API key name is required.");
        }

        if (name.Length > MaxNameLength)
        {
            return Invalid($"API key name must be at most {MaxNameLength} characters.");
        }

        if (!ApiKeyScopes.TryNormalize(draft.Scopes, out var scopes, out var scopeError))
        {
            return Invalid(scopeError ?? "One or more scopes are invalid.");
        }

        if (draft.ExpiresAt is { } expiresAt && expiresAt <= _timeProvider.GetUtcNow())
        {
            return Invalid("Expiration must be in the future.");
        }

        var material = ApiKeyToken.Generate();
        var created = await _store.CreateAsync(
            new PlatformApiKeyCreateRequest(
                companyId.Trim(),
                name,
                material.Prefix,
                material.Hash,
                scopes,
                string.IsNullOrWhiteSpace(actorUserId) ? null : actorUserId.Trim(),
                draft.ExpiresAt),
            cancellationToken);

        return new ApiKeyCreateOutcome(ApiKeyCreateStatus.Ok, created, material.Token, null);
    }

    public Task<IReadOnlyList<PlatformApiKeyRecord>> ListAsync(
        string companyId,
        CancellationToken cancellationToken) =>
        _store.ListAsync(companyId, cancellationToken);

    public Task<PlatformApiKeyRecord?> GetAsync(
        string companyId,
        Guid id,
        CancellationToken cancellationToken) =>
        _store.GetAsync(companyId, id, cancellationToken);

    public Task<ApiKeyRevokeOutcome> RevokeAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        CancellationToken cancellationToken) =>
        _store.RevokeAsync(
            companyId,
            id,
            string.IsNullOrWhiteSpace(actorUserId) ? null : actorUserId.Trim(),
            cancellationToken);

    private static ApiKeyCreateOutcome Invalid(string message) =>
        new(ApiKeyCreateStatus.Invalid, null, null, message);
}

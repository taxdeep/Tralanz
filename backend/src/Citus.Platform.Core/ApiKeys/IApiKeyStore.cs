namespace Citus.Platform.Core.ApiKeys;

/// <summary>
/// Persistence for <c>platform_api_keys</c>. Management methods are always
/// scoped to an explicit company id; only <see cref="FindByHashAsync"/> looks
/// across tenants because the request has not been attributed to a company
/// until the key hash resolves.
/// </summary>
public interface IApiKeyStore
{
    Task<PlatformApiKeyRecord> CreateAsync(PlatformApiKeyCreateRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlatformApiKeyRecord>> ListAsync(string companyId, CancellationToken cancellationToken);

    Task<PlatformApiKeyRecord?> GetAsync(string companyId, Guid id, CancellationToken cancellationToken);

    Task<ApiKeyRevokeOutcome> RevokeAsync(
        string companyId,
        Guid id,
        string? actorUserId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Looks up a key by its hash regardless of revocation / expiry state so
    /// the caller can apply <see cref="ApiKeyValidationPolicy"/>. Returns
    /// <c>null</c> when no key has this hash.
    /// </summary>
    Task<PlatformApiKeyAuthRecord?> FindByHashAsync(string keyHash, CancellationToken cancellationToken);

    Task TouchLastUsedAsync(Guid keyId, DateTimeOffset now, CancellationToken cancellationToken);
}

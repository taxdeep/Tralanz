using Citus.Accounting.Application.Abstractions;
using SharedKernel.Identity;

namespace Citus.Accounting.Application.Abstractions;

/// <summary>
/// Audit attribution for customer master writes. Exactly one of
/// <see cref="UserId"/> / <see cref="ApiKeyId"/> is normally set; API key
/// writes carry the key id (never the token or hash).
/// </summary>
public sealed record CustomerAuditActor(string? UserId, string? ApiKeyId, string? KeyPrefix)
{
    public static CustomerAuditActor FromUser(UserId userId) => new(userId.Value, null, null);

    public static CustomerAuditActor FromApiKey(Guid keyId, string? keyPrefix) => new(null, keyId.ToString("D"), keyPrefix);
}

public interface ICustomerAuditWriter
{
    Task WriteCreatedAsync(
        CompanyId companyId,
        CustomerAuditActor actor,
        CustomerRecord customer,
        CancellationToken cancellationToken);
}

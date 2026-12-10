using Citus.Platform.Core.Runtime;

namespace Citus.Platform.Core.Abstractions;

public interface IPlatformCompanyNameService
{
    Task<IReadOnlyList<CompanyNameWorkspace>> ListCompaniesAsync(CancellationToken cancellationToken);
    Task<CompanyNameProfile?> GetForUserAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken);
    Task<CompanyNameChangeResult?> RenameAsOwnerAsync(CompanyId companyId, UserId ownerId, string name, CancellationToken cancellationToken);
    Task<CompanyNameChangeResult?> RenameAsSysAdminAsync(CompanyId companyId, UserId sysAdminId, string name, CancellationToken cancellationToken);
}

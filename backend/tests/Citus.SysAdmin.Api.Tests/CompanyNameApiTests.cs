using System.Net;
using System.Net.Http.Json;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Runtime;
using Citus.Ui.Shared.Control;

namespace Citus.SysAdmin.Api.Tests;

public sealed partial class SysAdminNotificationReadinessApiContractTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("business-session")]
    public async Task CompanyName_RequiresSysAdminAuthentication(string? token)
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, token);
        var response = await client.PutAsJsonAsync("/control/companies/C000001/name", new { companyName = "New name" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(factory.CompanyNames.LastActor);
    }

    [Fact]
    public async Task CompanyName_UsesAuthenticatedOperatorAndRefreshesDirectory()
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, FakeSysAdminAuthRepository.ValidSessionToken);
        var response = await client.PutAsJsonAsync("/control/companies/C000001/name", new
        {
            companyName = "  新名称 Limited  ", sysAdminAccountId = UserId.FromOrdinal(999)
        });
        response.EnsureSuccessStatusCode();
        Assert.Equal(FakeSysAdminAuthRepository.ValidSysAdminAccountId, factory.CompanyNames.LastActor);
        var companies = await client.GetFromJsonAsync<CompanyWorkspaceSummary[]>("/control/companies");
        Assert.Equal("新名称 Limited", Assert.Single(companies!).CompanyName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Name\nAnother line")]
    public async Task CompanyName_RejectsInvalidName(string name)
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, FakeSysAdminAuthRepository.ValidSessionToken);
        var response = await client.PutAsJsonAsync("/control/companies/C000001/name", new { companyName = name });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private sealed class FakeCompanyNames : IPlatformCompanyNameService
    {
        public UserId? LastActor { get; private set; }
        private string _name = "Original Company";
        public Task<IReadOnlyList<CompanyNameWorkspace>> ListCompaniesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CompanyNameWorkspace>>([new(CompanyId.FromOrdinal(1), "EN202600001", _name, "CAD", true, "active", 1)]);
        public Task<CompanyNameProfile?> GetForUserAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) =>
            Task.FromResult<CompanyNameProfile?>(new(companyId, _name, true));
        public Task<CompanyNameChangeResult?> RenameAsOwnerAsync(CompanyId companyId, UserId ownerId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CompanyNameChangeResult?> RenameAsSysAdminAsync(CompanyId companyId, UserId sysAdminId, string name, CancellationToken cancellationToken)
        {
            var normalized = CompanyNamePolicy.Normalize(name);
            LastActor = sysAdminId;
            var result = new CompanyNameChangeResult(companyId, _name, normalized, _name != normalized);
            _name = normalized;
            return Task.FromResult<CompanyNameChangeResult?>(result);
        }
    }
}

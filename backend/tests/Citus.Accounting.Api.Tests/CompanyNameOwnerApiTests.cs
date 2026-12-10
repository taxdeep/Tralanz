using System.Net;
using System.Net.Http.Json;
using Citus.Accounting.Api.Tests.Infrastructure;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Accounts;
using Citus.Platform.Core.Runtime;
using Citus.Ui.Shared.Business;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Citus.Accounting.Api.Tests;

public sealed class CompanyNameOwnerApiTests
{
    [Fact]
    public async Task CompanyName_RequiresAuthentication()
    {
        using var factory = CreateFactory(); using var client = factory.CreateClient();
        var response = await client.PutAsJsonAsync("/accounting/company/profile/name", new { companyId = "C000001", companyName = "New" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CompanyName_OwnerSavesAndCannotSpoofActor()
    {
        using var factory = CreateFactory(); using var client = Client(factory, "owner", "U000001");
        var response = await client.PutAsJsonAsync("/accounting/company/profile/name", new { companyId = "C000001", companyName = "Renamed", userId = "U000099" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Renamed", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CompanyName_MemberCannotRenameEvenWithOwnerRoleInSessionDirectory()
    {
        using var factory = CreateFactory(); using var client = Client(factory, "member", "U000002");
        var response = await client.PutAsJsonAsync("/accounting/company/profile/name", new { companyId = "C000001", companyName = "Denied" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var profile = await client.GetFromJsonAsync<CompanyNameProfile>("/accounting/company/profile");
        Assert.False(profile!.CanEditName);
    }

    [Fact]
    public async Task CompanyName_RejectsStaleCompanyContext()
    {
        using var factory = CreateFactory(); using var client = Client(factory, "owner", "U000001");
        var response = await client.PutAsJsonAsync("/accounting/company/profile/name", new { companyId = "C000002", companyName = "Denied" });
        Assert.False(response.IsSuccessStatusCode);
    }

    private static WebApplicationFactory<global::Program> CreateFactory() => new AccountingApiApplicationFactory()
        .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPlatformCompanyNameService>(); services.AddSingleton<IPlatformCompanyNameService, Names>();
            services.RemoveAll<IPlatformBusinessSessionRepository>(); services.AddSingleton<IPlatformBusinessSessionRepository, Sessions>();
            services.RemoveAll<BusinessSessionDirectory>();
            services.AddSingleton(new BusinessSessionDirectory(Options.Create(new BusinessSessionOptions
            {
                Companies = [new() { Id = CompanyId.FromOrdinal(1), CompanyName = "Original", CompanyCode = "TEST", BaseCurrencyCode = "CAD" }],
                Users = [new() { Id = UserId.FromOrdinal(1), Roles = ["owner"], CompanyIds = [CompanyId.FromOrdinal(1)] },
                         new() { Id = UserId.FromOrdinal(2), Roles = ["owner"], CompanyIds = [CompanyId.FromOrdinal(1)] }]
            })));
        }));

    private static HttpClient Client(WebApplicationFactory<global::Program> factory, string token, string user)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(BusinessAuthHeaderNames.SessionToken, token);
        client.DefaultRequestHeaders.Add(BusinessSessionHeaderNames.UserId, user);
        client.DefaultRequestHeaders.Add(BusinessSessionHeaderNames.ActiveCompanyId, "C000001");
        return client;
    }

    private sealed class Names : IPlatformCompanyNameService
    {
        public Task<IReadOnlyList<CompanyNameWorkspace>> ListCompaniesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CompanyNameProfile?> GetForUserAsync(CompanyId companyId, UserId userId, CancellationToken cancellationToken) =>
            Task.FromResult<CompanyNameProfile?>(new(companyId, "Original", userId == UserId.FromOrdinal(1)));
        public Task<CompanyNameChangeResult?> RenameAsOwnerAsync(CompanyId companyId, UserId ownerId, string name, CancellationToken cancellationToken)
        {
            if (ownerId != UserId.FromOrdinal(1)) throw new UnauthorizedAccessException();
            return Task.FromResult<CompanyNameChangeResult?>(new(companyId, "Original", CompanyNamePolicy.Normalize(name), true));
        }
        public Task<CompanyNameChangeResult?> RenameAsSysAdminAsync(CompanyId companyId, UserId sysAdminId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Sessions : IPlatformBusinessSessionRepository
    {
        public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<PlatformBusinessSessionResult> ValidateSessionAsync(string sessionToken, CancellationToken cancellationToken) =>
            Task.FromResult(new PlatformBusinessSessionResult
            {
                Succeeded = sessionToken is "owner" or "member", UserId = UserId.FromOrdinal(sessionToken == "owner" ? 1 : 2),
                ActiveCompanyId = CompanyId.FromOrdinal(1)
            });
        public Task<PlatformBusinessSessionResult> AuthenticateAsync(string login, string password, TimeSpan sessionLifetime, string? remoteIp, string? userAgent, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlatformBusinessSessionResult> SwitchActiveCompanyAsync(string sessionToken, CompanyId activeCompanyId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlatformBusinessSessionResult> CompleteSecondFactorAsync(Guid challengeId, string verificationCode, TimeSpan sessionLifetime, string? remoteIp, string? userAgent, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RevokeSessionAsync(string sessionToken, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

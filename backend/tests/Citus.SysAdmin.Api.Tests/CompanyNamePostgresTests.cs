using Citus.Platform.Core.Runtime;
using Citus.Platform.Infrastructure.Persistence;
using Npgsql;

namespace Citus.SysAdmin.Api.Tests;

public sealed class CompanyNamePostgresTests
{
    private static readonly CompanyId Company = CompanyId.FromOrdinal(1);
    private static readonly UserId Owner = UserId.FromOrdinal(1);
    private static readonly UserId Admin = UserId.FromOrdinal(3);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompanyName_Postgres_OwnerOrSysAdminPersistsNameProfileAndAudit(bool sysAdmin)
    {
        await using var scope = await Scope.CreateAsync();
        if (scope is null) return;
        var result = sysAdmin
            ? await scope.Service.RenameAsSysAdminAsync(Company, Admin, "  AIRSWIFT 新名称 LIMITED  ", default)
            : await scope.Service.RenameAsOwnerAsync(Company, Owner, "  AIRSWIFT 新名称 LIMITED  ", default);
        Assert.NotNull(result);
        Assert.Equal("Original", result.PreviousName);
        Assert.Equal("AIRSWIFT 新名称 LIMITED", result.CompanyName);
        Assert.Equal(result.CompanyName, await scope.Scalar<string>("select legal_name from companies where id='C000001'"));
        Assert.Equal(result.CompanyName, await scope.Scalar<string>("select profile->>'companyName' from company_settings"));
        Assert.Equal(result.CompanyName, await scope.Scalar<string>("select profile->>'CompanyName' from company_settings"));
        Assert.Equal("Keep address", await scope.Scalar<string>("select profile->>'addressLine' from company_settings"));
        Assert.Equal(sysAdmin ? "sysadmin" : "business_user", await scope.Scalar<string>("select actor_type from audit_logs"));
        Assert.Equal(sysAdmin ? Admin.Value : Owner.Value, (await scope.Scalar<string>("select actor_id from audit_logs")).Trim());
        Assert.Equal("Original", await scope.Scalar<string>("select payload->>'previous_name' from audit_logs"));
        Assert.Equal("Other Company", await scope.Scalar<string>("select legal_name from companies where id='C000002'"));
        Assert.Equal(result.CompanyName, (await scope.Service.GetForUserAsync(Company, Owner, default))!.CompanyName);
        Assert.Contains(await scope.Service.ListCompaniesAsync(default), row => row.Id == Company && row.CompanyName == result.CompanyName);
    }

    [Theory]
    [InlineData("update company_memberships set is_owner=false,role='owner' where company_id='C000001' and user_id='U000001'")]
    [InlineData("update company_memberships set is_owner=true,role='user' where company_id='C000001' and user_id='U000001'")]
    public async Task CompanyName_Postgres_AcceptsBothOwnerRepresentations(string sql)
    {
        await using var scope = await Scope.CreateAsync(); if (scope is null) return;
        await scope.Execute(sql);
        Assert.True((await scope.Service.GetForUserAsync(Company, Owner, default))!.CanEditName);
        Assert.NotNull(await scope.Service.RenameAsOwnerAsync(Company, Owner, "Renamed", default));
    }

    [Theory]
    [InlineData("update company_memberships set is_active=false where user_id='U000001'")]
    [InlineData("update users set status='disabled' where id='U000001'")]
    [InlineData("update company_memberships set is_owner=false,role='user' where company_id='C000001' and user_id='U000001'")]
    public async Task CompanyName_Postgres_RejectsInactiveOrDemotedOwner(string sql)
    {
        await using var scope = await Scope.CreateAsync(); if (scope is null) return;
        await scope.Execute(sql);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.Service.RenameAsOwnerAsync(Company, Owner, "Denied", default));
        await AssertUnchanged(scope);
    }

    [Fact]
    public async Task CompanyName_Postgres_MembershipAndOwnershipAreCompanyScoped()
    {
        await using var scope = await Scope.CreateAsync(); if (scope is null) return;
        Assert.False((await scope.Service.GetForUserAsync(Company, UserId.FromOrdinal(2), default))!.CanEditName);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.Service.RenameAsOwnerAsync(Company, UserId.FromOrdinal(2), "Denied", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.Service.RenameAsOwnerAsync(CompanyId.FromOrdinal(2), Owner, "Denied", default));
        await AssertUnchanged(scope);
    }

    [Fact]
    public async Task CompanyName_Postgres_RejectsInactiveAdmin()
    {
        await using var scope = await Scope.CreateAsync(); if (scope is null) return;
        await scope.Execute("update sysadmin_accounts set status='disabled'");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.Service.RenameAsSysAdminAsync(Company, Admin, "Denied", default));
        await AssertUnchanged(scope);
    }

    [Fact]
    public async Task CompanyName_Postgres_NoChangeDoesNotWriteAudit()
    {
        await using var scope = await Scope.CreateAsync(); if (scope is null) return;
        Assert.False((await scope.Service.RenameAsOwnerAsync(Company, Owner, " Original ", default))!.Changed);
        await AssertUnchanged(scope);
    }

    [Fact]
    public async Task CompanyName_Postgres_AuditFailureRollsBackBothNames()
    {
        await using var scope = await Scope.CreateAsync(); if (scope is null) return;
        await scope.Execute("alter table audit_logs add constraint reject_test check (action<>'company_name_changed')");
        await Assert.ThrowsAsync<PostgresException>(() => scope.Service.RenameAsOwnerAsync(Company, Owner, "Must roll back", default));
        await AssertUnchanged(scope);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Name\nNext line")]
    public void CompanyName_RejectsInvalidNames(string? name) => Assert.Throws<InvalidOperationException>(() => CompanyNamePolicy.Normalize(name));

    [Fact]
    public void CompanyName_BoundsNameLength()
    {
        Assert.Equal(200, CompanyNamePolicy.Normalize(new string('名', 200)).Length);
        Assert.Throws<InvalidOperationException>(() => CompanyNamePolicy.Normalize(new string('名', 201)));
    }

    private static async Task AssertUnchanged(Scope scope)
    {
        Assert.Equal("Original", await scope.Scalar<string>("select legal_name from companies where id='C000001'"));
        Assert.Equal("Original", await scope.Scalar<string>("select profile->>'companyName' from company_settings"));
        Assert.Equal(0L, await scope.Scalar<long>("select count(*) from audit_logs"));
    }

    private sealed class Scope(string database, string schema) : IAsyncDisposable
    {
        private readonly string _connection = new NpgsqlConnectionStringBuilder(database) { SearchPath = schema }.ConnectionString;
        public PostgresPlatformCompanyNameService Service => new(new PlatformPostgresConnectionFactory(_connection));

        public static async Task<Scope?> CreateAsync()
        {
            var database = Environment.GetEnvironmentVariable("CITUS_SYSADMIN_TEST_DB");
            if (string.IsNullOrWhiteSpace(database)) return null;
            var schema = $"company_name_test_{Guid.NewGuid():N}";
            await using var connection = new NpgsqlConnection(database); await connection.OpenAsync();
            await using (var create = new NpgsqlCommand($"create schema {schema}", connection)) await create.ExecuteNonQueryAsync();
            var scope = new Scope(database, schema);
            try
            {
                await scope.Execute("""
                    create table companies(id char(7) primary key,entity_number text,legal_name text,status text,base_currency_code char(3),multi_currency_enabled bool,updated_at timestamptz);
                    create table users(id char(7) primary key,status text);
                    create table sysadmin_accounts(id char(7) primary key,status text);
                    create table company_memberships(company_id char(7),user_id char(7),role text,is_owner bool,is_active bool);
                    create table company_settings(company_id char(7),profile jsonb,updated_at timestamptz);
                    create table audit_logs(id uuid,company_id char(7),actor_type text,actor_id char(7),entity_type text,entity_id text,action text,payload jsonb,created_at timestamptz);
                    insert into companies values ('C000001','EN202600001','Original','active','CAD',true,now()),('C000002','EN202600002','Other Company','active','CAD',false,now());
                    insert into users values ('U000001','active'),('U000002','active');
                    insert into sysadmin_accounts values ('U000003','active');
                    insert into company_memberships values ('C000001','U000001','owner',true,true),('C000001','U000002','user',false,true),('C000002','U000002','owner',true,true);
                    insert into company_settings values ('C000001','{"companyName":"Original","CompanyName":"Original","addressLine":"Keep address"}',now());
                    """);
                return scope;
            }
            catch { await scope.DisposeAsync(); throw; }
        }

        public async Task Execute(string sql) { await using var c = new NpgsqlConnection(_connection); await c.OpenAsync(); await using var cmd = new NpgsqlCommand(sql, c); await cmd.ExecuteNonQueryAsync(); }
        public async Task<T> Scalar<T>(string sql) { await using var c = new NpgsqlConnection(_connection); await c.OpenAsync(); await using var cmd = new NpgsqlCommand(sql, c); return (T)(await cmd.ExecuteScalarAsync())!; }
        public async ValueTask DisposeAsync() { await using var c = new NpgsqlConnection(database); await c.OpenAsync(); await using var cmd = new NpgsqlCommand($"drop schema {schema} cascade", c); await cmd.ExecuteNonQueryAsync(); }
    }
}

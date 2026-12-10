using System.Text.Json;
using Citus.Platform.Core.Abstractions;
using Citus.Platform.Core.Runtime;
using Citus.Platform.Infrastructure.Persistence;
using Npgsql;

namespace Citus.SysAdmin.Api.Tests;

public sealed partial class SysAdminNotificationReadinessApiContractTests
{
    [Fact]
    public async Task AdminPasswordReset_Postgres_ChangesCredentialsAndInvalidatesOnlyTargetCredentials()
    {
        var database = Environment.GetEnvironmentVariable("CITUS_SYSADMIN_TEST_DB");
        if (string.IsNullOrWhiteSpace(database)) return;
        await using var scope = await PasswordResetDatabase.CreateAsync(database);
        var result = await scope.Repository.ResetAccountPasswordAsync(
            UserId.FromOrdinal(1), PasswordResetDatabase.NewPassword, "Assisted recovery", UserId.FromOrdinal(3), default);

        Assert.NotNull(result);
        Assert.Equal(2, result.RevokedSessionCount);
        Assert.True(scope.Hasher.VerifyPassword(PasswordResetDatabase.NewPassword,
            await scope.ScalarAsync<string>("select password_hash from users where id='U000001'")));
        Assert.False(scope.Hasher.VerifyPassword(PasswordResetDatabase.OldPassword,
            await scope.ScalarAsync<string>("select password_hash from users where id='U000001'")));
        Assert.NotEqual("old-stamp", await scope.ScalarAsync<string>("select security_stamp from users where id='U000001'"));
        Assert.Equal("totp_app", await scope.ScalarAsync<string>("select mfa_mode from users where id='U000001'"));
        Assert.Equal("disabled", await scope.ScalarAsync<string>("select status from users where id='U000001'"));
        Assert.Equal(0L, await scope.ScalarAsync<long>("select count(*) from business_sessions where user_id='U000001' and revoked_at is null"));
        Assert.Equal(1L, await scope.ScalarAsync<long>("select count(*) from business_sessions where user_id='U000002' and revoked_at is null"));
        Assert.Equal(0L, await scope.ScalarAsync<long>("select count(*) from account_password_reset_tokens where account_id='U000001' and used_at is null"));
        Assert.Equal(1L, await scope.ScalarAsync<long>("select count(*) from account_password_reset_tokens where account_id='U000002' and used_at is null"));
        Assert.Equal(0L, await scope.ScalarAsync<long>("select count(*) from account_verification_codes where user_id='U000001' and purpose in ('password_reset','password_change') and consumed_at is null"));
        Assert.Equal(1L, await scope.ScalarAsync<long>("select count(*) from account_verification_codes where user_id='U000001' and purpose='email_change' and consumed_at is null"));
        Assert.Equal(PasswordResetDatabase.OldHash, await scope.ScalarAsync<string>("select password_hash from users where id='U000002'"));
        Assert.Equal("U000003", (await scope.ScalarAsync<string>("select actor_id from audit_logs")).Trim());
        Assert.Equal("account_password_reset_by_admin", await scope.ScalarAsync<string>("select action from audit_logs"));
        var payload = await scope.ScalarAsync<string>("select payload::text from audit_logs");
        Assert.DoesNotContain(PasswordResetDatabase.NewPassword, payload);
        Assert.DoesNotContain("password_hash", payload);
        using var json = JsonDocument.Parse(payload);
        Assert.True(json.RootElement.GetProperty("email_verification_bypassed").GetBoolean());
        Assert.Equal("Assisted recovery", json.RootElement.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(1)] // A business user is not a platform operator.
    [InlineData(4)] // Disabled SysAdmin.
    [InlineData(99)] // Unknown actor.
    public async Task AdminPasswordReset_Postgres_RejectsUnprivilegedActor(long actorOrdinal)
    {
        var database = Environment.GetEnvironmentVariable("CITUS_SYSADMIN_TEST_DB");
        if (string.IsNullOrWhiteSpace(database)) return;
        await using var scope = await PasswordResetDatabase.CreateAsync(database);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.Repository.ResetAccountPasswordAsync(
            UserId.FromOrdinal(1), PasswordResetDatabase.NewPassword, "Test", UserId.FromOrdinal(actorOrdinal), default));
        await AssertPasswordResetRolledBackAsync(scope);
    }

    [Fact]
    public async Task AdminPasswordReset_Postgres_RollsBackCredentialsWhenAuditFails()
    {
        var database = Environment.GetEnvironmentVariable("CITUS_SYSADMIN_TEST_DB");
        if (string.IsNullOrWhiteSpace(database)) return;
        await using var scope = await PasswordResetDatabase.CreateAsync(database);
        await scope.ExecuteAsync("alter table audit_logs add constraint reject_reset_test check (action <> 'account_password_reset_by_admin')");
        await Assert.ThrowsAsync<PostgresException>(() => scope.Repository.ResetAccountPasswordAsync(
            UserId.FromOrdinal(1), PasswordResetDatabase.NewPassword, "Test", UserId.FromOrdinal(3), default));
        await AssertPasswordResetRolledBackAsync(scope);
    }

    [Fact]
    public async Task AdminPasswordReset_Postgres_CannotChangeSysAdminCredentials()
    {
        var database = Environment.GetEnvironmentVariable("CITUS_SYSADMIN_TEST_DB");
        if (string.IsNullOrWhiteSpace(database)) return;
        await using var scope = await PasswordResetDatabase.CreateAsync(database);
        Assert.Null(await scope.Repository.ResetAccountPasswordAsync(
            UserId.FromOrdinal(3), PasswordResetDatabase.NewPassword, "Test", UserId.FromOrdinal(3), default));
        Assert.Equal("operator-original-hash", await scope.ScalarAsync<string>("select password_hash from sysadmin_accounts where id='U000003'"));
        await AssertPasswordResetRolledBackAsync(scope);
    }

    [Fact]
    public async Task AdminPasswordReset_Postgres_WorksBeforeOptionalBusinessCredentialTablesExist()
    {
        var database = Environment.GetEnvironmentVariable("CITUS_SYSADMIN_TEST_DB");
        if (string.IsNullOrWhiteSpace(database)) return;
        await using var scope = await PasswordResetDatabase.CreateAsync(database);
        await scope.ExecuteAsync("drop table business_sessions,account_password_reset_tokens,account_verification_codes");
        var result = await scope.Repository.ResetAccountPasswordAsync(
            UserId.FromOrdinal(1), PasswordResetDatabase.NewPassword, "Test", UserId.FromOrdinal(3), default);
        Assert.NotNull(result);
        Assert.Equal(0, result.RevokedSessionCount);
        Assert.True(scope.Hasher.VerifyPassword(PasswordResetDatabase.NewPassword,
            await scope.ScalarAsync<string>("select password_hash from users where id='U000001'")));
    }

    private static async Task AssertPasswordResetRolledBackAsync(PasswordResetDatabase scope)
    {
        Assert.Equal(PasswordResetDatabase.OldHash, await scope.ScalarAsync<string>("select password_hash from users where id='U000001'"));
        Assert.Equal("old-stamp", await scope.ScalarAsync<string>("select security_stamp from users where id='U000001'"));
        Assert.Equal(2L, await scope.ScalarAsync<long>("select count(*) from business_sessions where user_id='U000001' and revoked_at is null"));
        Assert.Equal(1L, await scope.ScalarAsync<long>("select count(*) from account_password_reset_tokens where account_id='U000001' and used_at is null"));
        Assert.Equal(0L, await scope.ScalarAsync<long>("select count(*) from audit_logs"));
    }

    private sealed class PasswordResetDatabase(string database, string schema) : IAsyncDisposable
    {
        public const string OldPassword = "PreviousPassword123!";
        public const string NewPassword = "ReplacementPassword456!";
        public static readonly string OldHash = new SysAdminPasswordHasher().HashPassword(OldPassword);
        private readonly string _connectionString = new NpgsqlConnectionStringBuilder(database) { SearchPath = schema }.ConnectionString;
        public SysAdminPasswordHasher Hasher { get; } = new();
        public PostgresPlatformGovernanceRepository Repository => new(
            new PlatformPostgresConnectionFactory(_connectionString), new FakePlatformRuntimeStateRepository(),
            new UnavailablePasswordResetNotifications(), Hasher);

        public static async Task<PasswordResetDatabase> CreateAsync(string database)
        {
            var schema = $"admin_password_reset_{Guid.NewGuid():N}";
            await using (var connection = new NpgsqlConnection(database))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($"create schema {schema}", connection);
                await command.ExecuteNonQueryAsync();
            }
            var scope = new PasswordResetDatabase(database, schema);
            try
            {
                await scope.ExecuteAsync("""
                    create table users(id char(7) primary key,password_hash text,security_stamp text,status text,mfa_mode text,updated_at timestamptz);
                    create table sysadmin_accounts(id char(7) primary key,status text,password_hash text);
                    create table audit_logs(id uuid primary key,company_id char(7),actor_type text,actor_id char(7),entity_type text,entity_id text,action text,payload jsonb,created_at timestamptz);
                    create table business_sessions(user_id char(7),revoked_at timestamptz);
                    create table account_password_reset_tokens(account_id char(7),used_at timestamptz);
                    create table account_verification_codes(user_id char(7),purpose text,consumed_at timestamptz);
                    insert into sysadmin_accounts values ('U000003','active','operator-original-hash'),('U000004','disabled','disabled-operator-hash');
                    insert into business_sessions values ('U000001',null),('U000001',null),('U000002',null);
                    insert into account_password_reset_tokens values ('U000001',null),('U000002',null);
                    insert into account_verification_codes values ('U000001','password_reset',null),('U000001','password_change',null),('U000001','email_change',null);
                    """);
                await using var connection = new NpgsqlConnection(scope._connectionString);
                await connection.OpenAsync();
                await using var seed = new NpgsqlCommand("insert into users values ('U000001',@hash,'old-stamp','disabled','totp_app',now()),('U000002',@hash,'other-stamp','active','none',now())", connection);
                seed.Parameters.AddWithValue("hash", OldHash);
                await seed.ExecuteNonQueryAsync();
                return scope;
            }
            catch
            {
                await scope.DisposeAsync();
                throw;
            }
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<T> ScalarAsync<T>(string sql)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return (T)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(database);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"drop schema {schema} cascade", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class UnavailablePasswordResetNotifications : IPlatformVerificationNotificationSender
    {
        public string ProviderKey => throw new Exception("Direct reset must not consult notification configuration.");
        public string? GetConfigurationError() => throw new Exception("Direct reset must not consult notification configuration.");
        public Task<PlatformNotificationSendResult> SendVerificationAsync(PlatformVerificationNotificationMessage message, CancellationToken cancellationToken) =>
            throw new Exception("Direct reset must not send email.");
        public Task<PlatformNotificationSendResult> SendPasswordResetAsync(PasswordResetNotificationMessage message, CancellationToken cancellationToken) =>
            throw new Exception("Direct reset must not send email.");
        public Task<PlatformNotificationSendResult> SendPasswordResetLinkAsync(PasswordResetLinkNotificationMessage message, CancellationToken cancellationToken) =>
            throw new Exception("Direct reset must not send email.");
    }
}

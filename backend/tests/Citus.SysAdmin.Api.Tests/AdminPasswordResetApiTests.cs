using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Citus.Platform.Core.Runtime;
using Citus.Ui.Shared.Control;

namespace Citus.SysAdmin.Api.Tests;

public sealed partial class SysAdminNotificationReadinessApiContractTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("invalid-session")]
    [InlineData("business-session")]
    public async Task AdminPasswordReset_RequiresSysAdminSession(string? session)
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        if (session is not null)
        {
            client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, session);
        }

        var called = false;
        factory.GovernanceRepository.OnResetAccountPassword = (_, _, _, _, _) =>
        {
            called = true;
            throw new Exception("Unauthorized callers must not reach the password writer.");
        };
        var response = await client.PostAsJsonAsync("/control/accounts/U000001/password-reset",
            new { newPassword = "NewPassword123!" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(called);
    }

    [Fact]
    public async Task AdminPasswordReset_WorksWithoutNotificationReadiness_AndUsesSessionActor()
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, FakeSysAdminAuthRepository.ValidSessionToken);
        factory.RuntimeStateRepository.NotificationReadinessState = new PlatformNotificationReadinessState
        {
            ConfigPresent = false, TestStatus = "untested", VerificationReady = false
        };
        var target = UserId.FromOrdinal(1);
        factory.GovernanceRepository.OnResetAccountPassword = (account, password, reason, actor, _) =>
        {
            Assert.Equal(target, account);
            Assert.Equal("NewPassword123!", password);
            Assert.Equal("User requested assistance", reason);
            Assert.Equal(FakeSysAdminAuthRepository.ValidSysAdminAccountId, actor);
            return Task.FromResult<AdminPasswordResetResult?>(new()
            {
                AccountId = account, RevokedSessionCount = 2, ResetAtUtc = DateTimeOffset.UtcNow
            });
        };

        var response = await client.PostAsJsonAsync($"/control/accounts/{target}/password-reset", new
        {
            newPassword = "NewPassword123!", reason = "User requested assistance",
            sysAdminAccountId = UserId.FromOrdinal(999) // Client-supplied actor must be ignored.
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("NewPassword123!", body);
        var result = JsonSerializer.Deserialize<AdminPasswordResetResult>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(target, result!.AccountId);
        Assert.Equal(2, result.RevokedSessionCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("       ")]
    [InlineData("short")]
    [InlineData("  1234567  ")]
    public async Task AdminPasswordReset_RejectsWeakPasswordBeforeWriting(string? password)
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, FakeSysAdminAuthRepository.ValidSessionToken);
        factory.GovernanceRepository.OnResetAccountPassword = (_, _, _, _, _) =>
            throw new Exception("Invalid password must not reach the password writer.");

        var response = await client.PostAsJsonAsync("/control/accounts/U000001/password-reset", new { newPassword = password });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AdminPasswordReset_RejectsOversizedPassword()
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, FakeSysAdminAuthRepository.ValidSessionToken);
        var response = await client.PostAsJsonAsync("/control/accounts/U000001/password-reset", new { newPassword = new string('x', 257) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AdminPasswordReset_ReturnsNotFoundForUnknownUser()
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, FakeSysAdminAuthRepository.ValidSessionToken);
        var response = await client.PostAsJsonAsync("/control/accounts/U000001/password-reset", new { newPassword = "NewPassword123!" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AdminPasswordReset_RejectsInactiveOperator()
    {
        using var factory = new SysAdminNotificationApiApplicationFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(SysAdminAuthConstants.SessionHeaderName, FakeSysAdminAuthRepository.ValidSessionToken);
        factory.GovernanceRepository.OnResetAccountPassword = (_, _, _, _, _) => throw new UnauthorizedAccessException();
        var response = await client.PostAsJsonAsync("/control/accounts/U000001/password-reset", new { newPassword = "NewPassword123!" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}

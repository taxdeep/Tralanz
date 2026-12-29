using Citus.Business.Blazor.Services;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Business;
using SharedKernel.Identity;
using Xunit;

namespace Tests.UI;

/// <summary>
/// P1.6 rendering/performance unit tests (TRALANZ_PHASE1_DESIGN.md §8):
/// typed shell-state change categories and the company+version dictionary cache.
/// </summary>
public sealed class P16RenderingTests
{
    private static BusinessCompanySummary Company(int ordinal, string name = "Company") => new()
    {
        Id = CompanyId.FromOrdinal(ordinal),
        CompanyCode = $"C{ordinal:D6}",
        CompanyName = name,
        BaseCurrencyCode = "USD",
        MultiCurrencyEnabled = false
    };

    private static BusinessSessionContextSummary Context(int ordinal, string name = "Company") => new()
    {
        User = new BusinessUserSummary
        {
            Id = UserId.FromOrdinal(1),
            DisplayName = "P1.6 Tester",
            Email = "p16@example.test",
            Username = "p16"
        },
        ActiveCompany = Company(ordinal, name),
        AvailableCompanies = new[] { Company(ordinal, name) }
    };

    [Fact]
    public void ShellState_ModuleFlags_RaisesModuleNavAndLegacyNotifications()
    {
        var shell = new BusinessShellState();
        var kinds = new List<ShellChangeKind>();
        var legacyCalls = 0;
        shell.Changed += kinds.Add;
        shell.OnChanged += () => legacyCalls++;

        shell.ApplyModuleFlags(new Dictionary<string, bool> { ["task"] = true });

        var kind = Assert.Single(kinds);
        Assert.True(kind.HasFlag(ShellChangeKind.ModuleFlagsChanged));
        Assert.True(kind.HasFlag(ShellChangeKind.NavChanged));
        Assert.False(kind.HasFlag(ShellChangeKind.CompanyChanged));
        Assert.Equal(1, legacyCalls);
    }

    [Fact]
    public void ShellState_CompanyFormatting_RaisesOnlyCompanyChanged()
    {
        var shell = new BusinessShellState();
        shell.ApplySessionContext(Context(1));

        var kinds = new List<ShellChangeKind>();
        shell.Changed += kinds.Add;

        shell.ApplyMoneyDecimals(3);
        shell.ApplyDateFormat("mmddyyyy");

        Assert.Equal(2, kinds.Count);
        Assert.All(kinds, k => Assert.Equal(ShellChangeKind.CompanyChanged, k));
        Assert.Equal(3, shell.MoneyDecimals);
        Assert.Equal("mmddyyyy", shell.DateFormat);
    }

    [Fact]
    public void ShellState_CompanyRename_RaisesCompanyAndNav()
    {
        var shell = new BusinessShellState();
        shell.ApplySessionContext(Context(1));

        var kinds = new List<ShellChangeKind>();
        shell.Changed += kinds.Add;

        shell.ApplyCompanyName(CompanyId.FromOrdinal(1), "Renamed Co");

        var kind = Assert.Single(kinds);
        Assert.True(kind.HasFlag(ShellChangeKind.CompanyChanged));
        Assert.True(kind.HasFlag(ShellChangeKind.NavChanged));
        Assert.False(kind.HasFlag(ShellChangeKind.ModuleFlagsChanged));
        Assert.Equal("Renamed Co", shell.ActiveCompany.CompanyName);
    }

    [Fact]
    public void ShellState_SessionSwap_RaisesCompanyModuleNavAndSession()
    {
        var shell = new BusinessShellState();
        var kinds = new List<ShellChangeKind>();
        shell.Changed += kinds.Add;

        shell.ApplyAuthenticatedSession("token", new BusinessAuthSessionSummary
        {
            User = Context(1).User,
            ActiveCompany = Company(1),
            AvailableCompanies = new[] { Company(1) }
        });

        var kind = Assert.Single(kinds);
        Assert.True(kind.HasFlag(ShellChangeKind.CompanyChanged));
        Assert.True(kind.HasFlag(ShellChangeKind.ModuleFlagsChanged));
        Assert.True(kind.HasFlag(ShellChangeKind.NavChanged));
        Assert.True(kind.HasFlag(ShellChangeKind.SessionChanged));

        kinds.Clear();
        shell.UpdateUserDisplayName("New Name");
        Assert.Equal(ShellChangeKind.SessionChanged, Assert.Single(kinds));
    }

    [Fact]
    public async Task Cache_ReusesEntryForSameCompanyAndKey()
    {
        var shell = new BusinessShellState();
        shell.ApplySessionContext(Context(1));
        var cache = new CompanyDictionaryCache(shell);
        var calls = 0;

        async Task<string[]> Load()
        {
            calls++;
            await Task.Yield();
            return new[] { "a", "b" };
        }

        var first = await cache.GetOrAddAsync("accounts", Load);
        var second = await cache.GetOrAddAsync("accounts", Load);

        Assert.Same(first, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Cache_Invalidate_ReloadsNextCall()
    {
        var shell = new BusinessShellState();
        shell.ApplySessionContext(Context(1));
        var cache = new CompanyDictionaryCache(shell);
        var calls = 0;

        async Task<int> Load()
        {
            calls++;
            await Task.Yield();
            return calls;
        }

        Assert.Equal(1, await cache.GetOrAddAsync("items", Load));
        cache.Invalidate();
        Assert.Equal(2, await cache.GetOrAddAsync("items", Load));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cache_CompanyChange_InvalidatesEntries()
    {
        var shell = new BusinessShellState();
        shell.ApplySessionContext(Context(1));
        var cache = new CompanyDictionaryCache(shell);
        var calls = 0;

        async Task<string> Load()
        {
            calls++;
            await Task.Yield();
            return shell.ActiveCompany.CompanyCode;
        }

        Assert.Equal("C000001", await cache.GetOrAddAsync("accounts", Load));
        var versionBefore = cache.Version;

        shell.ApplySessionContext(Context(2));

        Assert.True(cache.Version > versionBefore);
        Assert.Equal("C000002", await cache.GetOrAddAsync("accounts", Load));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cache_FailedLoad_IsNotCached()
    {
        var shell = new BusinessShellState();
        shell.ApplySessionContext(Context(1));
        var cache = new CompanyDictionaryCache(shell);
        var calls = 0;

        async Task<string> Load()
        {
            calls++;
            await Task.Yield();
            if (calls == 1) throw new InvalidOperationException("boom");
            return "ok";
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetOrAddAsync("accounts", Load));
        Assert.Equal("ok", await cache.GetOrAddAsync("accounts", Load));
        Assert.Equal(2, calls);
    }
}

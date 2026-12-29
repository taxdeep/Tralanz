using Citus.Business.Blazor.State;

namespace Citus.Business.Blazor.Services;

/// <summary>
/// P1.6 circuit-scoped cache for dropdown / dictionary reads (accounts,
/// items, tax code sets, currencies, payment terms…). Entries are keyed by
/// the active company AND a version that advances whenever the company
/// changes or <see cref="Invalidate"/> is called after a mutation that can
/// alter a dictionary (for example creating an account in Chart of Accounts).
/// Components call <see cref="GetOrAddAsync{T}"/> instead of hitting the API
/// for the same list on every page mount; concurrent callers share one
/// in-flight load and failed loads are never cached.
/// </summary>
public sealed class CompanyDictionaryCache : IDisposable
{
    private readonly BusinessShellState _shell;
    private readonly Dictionary<(string Company, int Version, string Key), object> _entries = new();
    private int _version;

    public CompanyDictionaryCache(BusinessShellState shell)
    {
        _shell = shell;
        _shell.Changed += HandleShellChanged;
    }

    /// <summary>Current cache generation. Advances on invalidation / company change.</summary>
    public int Version => _version;

    public Task<T> GetOrAddAsync<T>(string key, Func<Task<T>> loader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(loader);

        var cacheKey = (_shell.ActiveCompany.Id.Value, _version, key);
        if (_entries.TryGetValue(cacheKey, out var cached) && cached is Task<T> typed)
        {
            return typed;
        }

        var task = LoadAsync(cacheKey, loader);
        _entries[cacheKey] = task;
        return task;
    }

    private async Task<T> LoadAsync<T>((string Company, int Version, string Key) cacheKey, Func<Task<T>> loader)
    {
        try
        {
            return await loader();
        }
        catch
        {
            // A failed fetch must not poison the cache: drop the in-flight
            // entry so the next call retries.
            if (_entries.TryGetValue(cacheKey, out var current) && current is Task<T>)
            {
                _entries.Remove(cacheKey);
            }
            throw;
        }
    }

    /// <summary>
    /// Drops every cached dictionary by advancing the version. Called after
    /// write operations that can change a dropdown's contents and whenever
    /// the active company changes.
    /// </summary>
    public void Invalidate()
    {
        _version++;
        _entries.Clear();
    }

    private void HandleShellChanged(ShellChangeKind kind)
    {
        if ((kind & ShellChangeKind.CompanyChanged) != 0)
        {
            Invalidate();
        }
    }

    public void Dispose()
    {
        _shell.Changed -= HandleShellChanged;
    }
}

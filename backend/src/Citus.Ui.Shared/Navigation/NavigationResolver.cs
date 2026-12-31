namespace Citus.Ui.Shared.Navigation;

public sealed record NavResolution(NavModule Module, NavMenuItem Item);

/// <summary>
/// Maps a base-relative route to the navigation module and item it belongs
/// to. Every item's <see cref="NavMenuItem.Href"/> and
/// <see cref="NavMenuItem.AlsoMatches"/> are treated as segment prefixes;
/// the longest matching prefix wins, so <c>settings/tax-return</c> resolves
/// to the item claiming that path rather than the one claiming
/// <c>settings</c>. Query string and fragment are ignored.
/// </summary>
public static class NavigationResolver
{
    public static NavResolution? Resolve(IEnumerable<NavModule> modules, string? relativePath)
    {
        var path = Split(relativePath);
        if (path.Length == 0)
        {
            return null;
        }

        NavResolution? best = null;
        var bestLength = 0;
        foreach (var module in modules)
        {
            foreach (var item in module.Items)
            {
                foreach (var pattern in item.AlsoMatches.Prepend(item.Href))
                {
                    var length = MatchLength(Split(pattern), path);
                    if (length > bestLength)
                    {
                        best = new NavResolution(module, item);
                        bestLength = length;
                    }
                }
            }
        }

        return best;
    }

    private static int MatchLength(string[] pattern, string[] path)
    {
        if (pattern.Length == 0 || pattern.Length > path.Length)
        {
            return 0;
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != "*" && !string.Equals(pattern[i], path[i], StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
        }

        return pattern.Length;
    }

    private static string[] Split(string? route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return Array.Empty<string>();
        }

        var end = route.IndexOfAny(['?', '#']);
        var trimmed = end < 0 ? route : route[..end];
        return trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
    }
}

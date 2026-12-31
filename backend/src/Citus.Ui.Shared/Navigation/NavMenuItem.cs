using Citus.Ui.Shared.Icons;

namespace Citus.Ui.Shared.Navigation;

public sealed record class NavMenuItem
{
    public string Title { get; init; } = string.Empty;

    public string Href { get; init; } = string.Empty;

    public IconName Icon { get; init; } = IconName.LayoutDashboard;

    /// <summary>
    /// Optional per-company module-flag key. When non-null the nav
    /// menu hides the item unless the company has the matching module
    /// enabled. Always-on items leave this null and render
    /// unconditionally.
    /// </summary>
    public string? ModuleKey { get; init; }

    /// <summary>
    /// Extra route prefixes that also activate this item (detail / create
    /// routes outside <see cref="Href"/>'s prefix, alias routes). Segments
    /// are matched case-insensitively; a <c>*</c> segment matches any one
    /// segment. See <see cref="NavigationResolver"/>.
    /// </summary>
    public IReadOnlyList<string> AlsoMatches { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Optional group tag. Secondary navigation draws a divider wherever the
    /// group changes between neighbouring items.
    /// </summary>
    public string? Group { get; init; }
}

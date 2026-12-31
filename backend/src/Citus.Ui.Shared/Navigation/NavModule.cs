using Citus.Ui.Shared.Icons;

namespace Citus.Ui.Shared.Navigation;

/// <summary>
/// A first-level navigation entry (sidebar row). Its <see cref="Items"/> are
/// the second-level entries shown in the sidebar flyout and the secondary
/// navigation bar. A module with a single item is a leaf: the sidebar row
/// links straight to it and no secondary bar is rendered.
/// </summary>
public sealed record class NavModule
{
    /// <summary>Stable key (e.g. <c>sales</c>); titles may change, keys do not.</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }

    public IconName Icon { get; init; } = IconName.LayoutDashboard;

    /// <summary>
    /// Optional per-company module-flag key. When set and the module is not
    /// enabled, the whole entry is hidden.
    /// </summary>
    public string? ModuleKey { get; init; }

    public IReadOnlyList<NavMenuItem> Items { get; init; } = Array.Empty<NavMenuItem>();
}

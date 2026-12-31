namespace Citus.Ui.Shared.Reports;

public enum ReportLineKind
{
    /// <summary>Collapsible section heading (Income, Assets, …).</summary>
    Section,

    /// <summary>A parent account that has sub-accounts; collapsible.</summary>
    Group,

    /// <summary>A leaf account row.</summary>
    Account,

    /// <summary>"Total for {parent}" closing a <see cref="Group"/>.</summary>
    GroupTotal,

    /// <summary>"Total {section}" closing a <see cref="Section"/>.</summary>
    SectionTotal,

    /// <summary>Derived figure between or after sections (Gross Profit, Net Income).</summary>
    Summary,
}

/// <summary>
/// One rendered report row. <paramref name="Ancestors"/> lists the keys of the
/// collapsible rows that contain it, so hiding a section or group hides every
/// row beneath it. A collapsed <see cref="ReportLineKind.Section"/> or
/// <see cref="ReportLineKind.Group"/> shows <paramref name="CollapsedValues"/>
/// (its subtotal) in place of <paramref name="Values"/>.
/// </summary>
public sealed record ReportLine(
    string Key,
    ReportLineKind Kind,
    string Label,
    int Level,
    IReadOnlyList<decimal?> Values,
    IReadOnlyList<string> Ancestors,
    IReadOnlyList<decimal?>? CollapsedValues = null)
{
    public bool IsCollapsible => Kind is ReportLineKind.Section or ReportLineKind.Group;
}

/// <summary>An account's amounts, one per report column.</summary>
public sealed record ReportAccountAmount(Guid AccountId, string Code, string Name, IReadOnlyList<decimal> Values);

/// <summary>Chart-of-accounts entry used to place an account under its parent.</summary>
public sealed record ReportChartAccount(Guid Id, string Code, string Name, Guid? ParentId);

/// <summary>
/// Turns flat per-account amounts into indented report rows: each parent
/// account (taken from the chart, even when it has no postings of its own)
/// heads its sub-accounts and closes with a "Total for" row.
/// </summary>
public static class ReportLineBuilder
{
    private const int MaxDepth = 12;

    /// <summary>Builds a whole section and returns its rows plus its column totals.</summary>
    public static (IReadOnlyList<ReportLine> Lines, decimal[] Totals) BuildSection(
        string sectionKey,
        string title,
        IReadOnlyList<ReportAccountAmount> rows,
        IReadOnlyDictionary<Guid, ReportChartAccount> chart,
        int columnCount)
    {
        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var node = GetOrAdd(nodes, KeyOf(row.AccountId, row.Code), row.Code, row.Name, columnCount);
            for (var i = 0; i < columnCount && i < row.Values.Count; i++)
            {
                node.Own[i] += row.Values[i];
            }
            node.HasOwnRow = true;

            // Walk up the chart so parents without postings still head their children.
            var childKey = node.Key;
            var parentId = chart.TryGetValue(row.AccountId, out var self) ? self.ParentId : null;
            var depth = 0;
            while (parentId is { } pid && chart.TryGetValue(pid, out var parent) && depth++ < MaxDepth)
            {
                var parentNode = GetOrAdd(nodes, KeyOf(parent.Id, parent.Code), parent.Code, parent.Name, columnCount);
                if (parentNode.Key == childKey || IsAncestor(nodes, childKey, parentNode.Key))
                {
                    break; // malformed cycle in the chart; keep the account at its current depth
                }

                var child = nodes[childKey];
                if (child.ParentKey is null)
                {
                    child.ParentKey = parentNode.Key;
                    parentNode.Children.Add(child);
                }

                childKey = parentNode.Key;
                parentId = parent.ParentId;
            }
        }

        var lines = new List<ReportLine>();
        var totals = new decimal[columnCount];
        var roots = nodes.Values.Where(n => n.ParentKey is null).OrderBy(n => n.Code, StringComparer.OrdinalIgnoreCase).ToList();
        var body = new List<ReportLine>();
        foreach (var root in roots)
        {
            var subtotal = Emit(root, 1, [sectionKey], body);
            for (var i = 0; i < columnCount; i++)
            {
                totals[i] += subtotal[i];
            }
        }

        var totalValues = Box(totals);
        lines.Add(new ReportLine(sectionKey, ReportLineKind.Section, title, 0, Blank(columnCount), [], totalValues));
        lines.AddRange(body);
        lines.Add(new ReportLine(sectionKey + ":total", ReportLineKind.SectionTotal, $"Total {title}", 0, totalValues, [sectionKey]));
        return (lines, totals);
    }

    public static ReportLine Summary(string key, string label, IReadOnlyList<decimal> values) =>
        new(key, ReportLineKind.Summary, label, 0, Box(values), []);

    public static string LabelOf(string code, string name) =>
        string.IsNullOrWhiteSpace(code) ? name : $"{code} {name}";

    private static decimal[] Emit(Node node, int level, IReadOnlyList<string> ancestors, List<ReportLine> output)
    {
        var columnCount = node.Own.Length;
        var label = LabelOf(node.Code, node.Name);
        if (node.Children.Count == 0)
        {
            output.Add(new ReportLine(node.Key, ReportLineKind.Account, label, level, Box(node.Own), ancestors));
            return node.Own;
        }

        var headerIndex = output.Count;
        output.Add(null!); // placeholder until the subtotal is known
        var subtotal = (decimal[])node.Own.Clone();
        var childAncestors = ancestors.Append(node.Key).ToArray();
        foreach (var child in node.Children.OrderBy(c => c.Code, StringComparer.OrdinalIgnoreCase))
        {
            var childTotal = Emit(child, level + 1, childAncestors, output);
            for (var i = 0; i < columnCount; i++)
            {
                subtotal[i] += childTotal[i];
            }
        }

        // A parent's own postings show on its heading row; otherwise the row is blank.
        var ownValues = node.HasOwnRow && node.Own.Any(v => v != 0m) ? Box(node.Own) : Blank(columnCount);
        output[headerIndex] = new ReportLine(node.Key, ReportLineKind.Group, label, level, ownValues, ancestors, Box(subtotal));
        output.Add(new ReportLine(node.Key + ":total", ReportLineKind.GroupTotal, $"Total for {label}", level, Box(subtotal), childAncestors));
        return subtotal;
    }

    private static bool IsAncestor(Dictionary<string, Node> nodes, string key, string candidate)
    {
        var current = nodes[candidate].ParentKey;
        for (var guard = 0; current is not null && guard < MaxDepth; guard++)
        {
            if (current == key)
            {
                return true;
            }

            current = nodes[current].ParentKey;
        }

        return false;
    }

    private static Node GetOrAdd(Dictionary<string, Node> nodes, string key, string code, string name, int columnCount)
    {
        if (!nodes.TryGetValue(key, out var node))
        {
            node = new Node(key, code, name, new decimal[columnCount]);
            nodes[key] = node;
        }

        return node;
    }

    private static string KeyOf(Guid id, string code) =>
        id == Guid.Empty ? "code:" + code : "acct:" + id.ToString("N");

    private static decimal?[] Box(IReadOnlyList<decimal> values) => values.Select(v => (decimal?)v).ToArray();

    private static decimal?[] Blank(int count) => new decimal?[count];

    private sealed class Node(string key, string code, string name, decimal[] own)
    {
        public string Key { get; } = key;
        public string Code { get; } = code;
        public string Name { get; } = name;
        public decimal[] Own { get; } = own;
        public bool HasOwnRow { get; set; }
        public string? ParentKey { get; set; }
        public List<Node> Children { get; } = [];
    }
}

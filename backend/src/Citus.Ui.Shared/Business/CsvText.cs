using System.Text;

namespace Citus.Ui.Shared.Business;

/// <summary>
/// Minimal RFC 4180-style CSV text writer shared by the list bulk-export
/// paths (P1.4, TRALANZ_PHASE1_DESIGN.md §6). Pure, allocation-light, and
/// independent of any browser or company context so the export contract
/// stays unit-testable.
/// </summary>
public static class CsvText
{
    /// <summary>Records are CRLF-terminated so the output is identical on every platform.</summary>
    public const string LineEnding = "\r\n";

    /// <summary>
    /// Quotes a field only when it contains a comma, quote, CR or LF, doubling
    /// embedded quotes per RFC 4180. Null and empty fields become empty cells.
    /// </summary>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0) return value;

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    /// <summary>
    /// Builds a header row followed by one record per row. Cells are escaped
    /// individually; row order is preserved as supplied by the caller.
    /// </summary>
    public static string Build(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string?>> rows)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);

        var sb = new StringBuilder();
        AppendRecord(sb, headers);
        foreach (var row in rows)
        {
            AppendRecord(sb, row);
        }

        return sb.ToString();
    }

    private static void AppendRecord(StringBuilder sb, IReadOnlyList<string?> cells)
    {
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Escape(cells[i]));
        }

        sb.Append(LineEnding);
    }
}

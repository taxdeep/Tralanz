using System.Text;

namespace Citus.Platform.Core.Imports;

/// <summary>Raised when an uploaded CSV cannot be parsed under RFC 4180 rules.</summary>
public sealed class ImportCsvException(string message) : Exception(message);

/// <summary>One CSV data record (header excluded). RowNumber is 1-based over data rows.</summary>
public sealed record class CsvDataRow(int RowNumber, IReadOnlyList<string> Cells);

/// <summary>Parsed CSV: trimmed header names in file order plus data rows.</summary>
public sealed record class ImportCsvDocument(IReadOnlyList<string> Headers, IReadOnlyList<CsvDataRow> Rows);

/// <summary>
/// Pure RFC 4180 reader for staged imports (P2.5). Handles UTF-8 BOM, CRLF /
/// LF / CR line endings, quoted fields with embedded commas, doubled quotes
/// and embedded newlines, trailing empty cells and skipped blank lines. It
/// does not trim cell values — kind normalization owns whitespace handling.
/// </summary>
public static class ImportCsv
{
    public const int MaxColumns = 200;

    public static ImportCsvDocument Parse(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            throw new ImportCsvException("CSV file is empty.");
        }

        var text = content[0] == '\uFEFF' ? content[1..] : content;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ImportCsvException("CSV file is empty.");
        }

        var records = ParseRecords(text);
        if (records.Count == 0)
        {
            throw new ImportCsvException("CSV file is empty.");
        }

        var rawHeaders = records[0];
        if (rawHeaders.Count > MaxColumns)
        {
            throw new ImportCsvException($"CSV header has more than {MaxColumns} columns.");
        }

        var headers = new List<string>(rawHeaders.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rawHeaders.Count; i++)
        {
            var header = rawHeaders[i].Trim();
            if (header.Length == 0)
            {
                throw new ImportCsvException($"CSV header column {i + 1} is blank.");
            }

            if (!seen.Add(header))
            {
                throw new ImportCsvException($"CSV header contains duplicate column '{header}'.");
            }

            headers.Add(header);
        }

        if (records.Count == 1)
        {
            throw new ImportCsvException("CSV file has no data rows.");
        }

        var rows = new List<CsvDataRow>(records.Count - 1);
        for (var r = 1; r < records.Count; r++)
        {
            var cells = records[r];
            if (cells.Count > headers.Count)
            {
                throw new ImportCsvException(
                    $"Row {rows.Count + 1} has {cells.Count} columns but the header defines {headers.Count}.");
            }

            if (rows.Count >= ImportLimits.MaxRows)
            {
                throw new ImportCsvException($"CSV file has more than {ImportLimits.MaxRows} data rows.");
            }

            string[] padded;
            if (cells.Count == headers.Count)
            {
                padded = cells.ToArray();
            }
            else
            {
                padded = new string[headers.Count];
                for (var c = 0; c < headers.Count; c++)
                {
                    padded[c] = c < cells.Count ? cells[c] : string.Empty;
                }
            }

            rows.Add(new CsvDataRow(rows.Count + 1, padded));
        }

        return new ImportCsvDocument(headers, rows);
    }

    private static List<List<string>> ParseRecords(string text)
    {
        var records = new List<List<string>>();
        var i = 0;
        var length = text.Length;

        while (i < length)
        {
            // Skip fully blank lines (no characters before the line terminator).
            if (text[i] == '\r' || text[i] == '\n')
            {
                i = SkipNewLine(text, i);
                continue;
            }

            var record = new List<string>();
            while (true)
            {
                if (i < length && text[i] == '"')
                {
                    i++;
                    var sb = new StringBuilder();
                    var closed = false;
                    while (i < length)
                    {
                        var ch = text[i];
                        if (ch == '"')
                        {
                            if (i + 1 < length && text[i + 1] == '"')
                            {
                                sb.Append('"');
                                i += 2;
                                continue;
                            }

                            i++;
                            closed = true;
                            break;
                        }

                        sb.Append(ch);
                        i++;
                    }

                    if (!closed)
                    {
                        throw new ImportCsvException(
                            $"Row {records.Count + 1}: unterminated quoted field.");
                    }

                    record.Add(sb.ToString());
                    if (i < length && text[i] == ',')
                    {
                        i++;
                        continue;
                    }

                    if (i >= length)
                    {
                        break;
                    }

                    if (text[i] == '\r' || text[i] == '\n')
                    {
                        i = SkipNewLine(text, i);
                        break;
                    }

                    throw new ImportCsvException(
                        $"Row {records.Count + 1}: unexpected character after closing quote.");
                }

                var start = i;
                while (i < length && text[i] != ',' && text[i] != '\r' && text[i] != '\n')
                {
                    i++;
                }

                record.Add(text[start..i]);
                if (i < length && text[i] == ',')
                {
                    i++;
                    continue;
                }

                if (i >= length)
                {
                    break;
                }

                i = SkipNewLine(text, i);
                break;
            }

            records.Add(record);
        }

        return records;
    }

    private static int SkipNewLine(string text, int index)
    {
        if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n')
        {
            return index + 2;
        }

        return index + 1;
    }
}

/// <summary>
/// Builds the downloadable errors CSV: the original columns in upload order
/// plus an <c>error</c> column, RFC 4180 escaped and CRLF terminated.
/// </summary>
public static class ImportCsvErrorFile
{
    public static string Build(IReadOnlyList<string> columns, IEnumerable<ImportRowRecord> rows)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);

        var sb = new StringBuilder();
        var headerCells = new string[columns.Count + 1];
        for (var i = 0; i < columns.Count; i++)
        {
            headerCells[i] = columns[i];
        }

        headerCells[columns.Count] = "error";
        AppendRecord(sb, headerCells);

        foreach (var row in rows)
        {
            if (row.Status is not (ImportRowStatuses.Invalid or ImportRowStatuses.Skipped))
            {
                continue;
            }

            var cells = new string[columns.Count + 1];
            for (var i = 0; i < columns.Count; i++)
            {
                cells[i] = row.Raw.TryGetValue(columns[i], out var value) ? value : string.Empty;
            }

            cells[columns.Count] = string.Join("; ", row.Errors);
            AppendRecord(sb, cells);
        }

        return sb.ToString();
    }

    private static void AppendRecord(StringBuilder sb, IReadOnlyList<string> cells)
    {
        for (var i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(Escape(cells[i]));
        }

        sb.Append("\r\n");
    }

    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.IndexOfAny([',', '"', '\r', '\n']) < 0
            ? value
            : $"\"{value.Replace("\"", "\"\"")}\"";
    }
}

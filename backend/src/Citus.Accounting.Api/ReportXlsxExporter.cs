using System.Globalization;
using System.IO.Compression;
using System.Text;
using Citus.Accounting.Application.Reports;

namespace Citus.Accounting.Api;

/// <summary>
/// Minimal, dependency-free .xlsx writer that renders a
/// <see cref="ReportExportLayout"/> as a single-sheet workbook. Uses
/// System.IO.Compression (ZipArchive) to emit the OOXML package directly —
/// no third-party Excel library required. Supports the accounting report
/// shape: section headers, indented rows, right-aligned currency cells and
/// bold subtotal rows.
/// </summary>
public static class ReportXlsxExporter
{
    public static byte[] Export(ReportExportLayout layout, bool withGrouping)
    {
        ArgumentNullException.ThrowIfNull(layout);

        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteContentTypes(archive);
            WriteRels(archive);
            WriteWorkbook(archive);
            WriteWorkbookRels(archive);
            WriteStyles(archive);
            WriteSheet(archive, layout, withGrouping);
            WriteCoreProps(archive, layout);
        }

        return stream.ToArray();
    }

    private static void WriteContentTypes(ZipArchive archive)
    {
        var xml =
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
              <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
              <Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/>
            </Types>
            """;
        WriteEntry(archive, "[Content_Types].xml", xml);
    }

    private static void WriteRels(ZipArchive archive)
    {
        var xml =
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
              <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/>
            </Relationships>
            """;
        WriteEntry(archive, "_rels/.rels", xml);
    }

    private static void WriteWorkbook(ZipArchive archive)
    {
        var xml =
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets>
                <sheet name="Report" sheetId="1" r:id="rId1"/>
              </sheets>
            </workbook>
            """;
        WriteEntry(archive, "xl/workbook.xml", xml);
    }

    private static void WriteWorkbookRels(ZipArchive archive)
    {
        var xml =
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
              <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
            </Relationships>
            """;
        WriteEntry(archive, "xl/_rels/workbook.xml.rels", xml);
    }

    private static void WriteStyles(ZipArchive archive)
    {
        // Styles: 0 default, 1 bold, 2 right-aligned, 3 right-aligned currency.
        var xml =
            """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <fonts count="2">
                <font><sz val="11"/><name val="Calibri"/></font>
                <font><b/><sz val="11"/><name val="Calibri"/></font>
              </fonts>
              <fills count="1"><fill><patternFill patternType="none"/></fill></fills>
              <borders count="1"><border/></borders>
              <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
              <cellXfs count="4">
                <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0"/>
                <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment horizontal="right"/></xf>
                <xf numFmtId="4" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyAlignment="1"><alignment horizontal="right"/></xf>
              </cellXfs>
            </styleSheet>
            """;
        WriteEntry(archive, "xl/styles.xml", xml);
    }

    private static void WriteCoreProps(ZipArchive archive, ReportExportLayout layout)
    {
        var xml =
            $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
              <dc:title>{XmlEscape(layout.ReportTitle)}</dc:title>
              <dc:creator>{XmlEscape(layout.CompanyName)}</dc:creator>
              <dcterms:created xsi:type="dcterms:W3CDTF">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:created>
            </cp:coreProperties>
            """;
        WriteEntry(archive, "docProps/core.xml", xml);
    }

    private static void WriteSheet(ZipArchive archive, ReportExportLayout layout, bool withGrouping)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
        sb.Append("<cols>");
        sb.Append("<col min=\"1\" max=\"1\" width=\"18\" customWidth=\"1\"/>");
        sb.Append("<col min=\"2\" max=\"2\" width=\"42\" customWidth=\"1\"/>");
        sb.Append("<col min=\"3\" max=\"3\" width=\"16\" customWidth=\"1\"/>");
        sb.Append("</cols>");
        sb.Append("<sheetData>");

        var rowIndex = 1;

        // Title block.
        AppendCell(sb, rowIndex, 1, layout.ReportTitle, StyleBold);
        AppendCell(sb, rowIndex, 2, layout.Subtitle ?? string.Empty, StyleDefault);
        AppendCell(sb, rowIndex, 3, layout.BaseCurrencyCode, StyleDefault);
        rowIndex++;

        if (!string.IsNullOrWhiteSpace(layout.CompanyName))
        {
            AppendCell(sb, rowIndex, 1, layout.CompanyName, StyleDefault);
            rowIndex++;
        }

        rowIndex++; // blank spacer row

        foreach (var section in layout.Sections)
        {
            // Section header.
            AppendCell(sb, rowIndex, 1, section.Title, StyleBold);
            rowIndex++;

            // Column headers.
            AppendCell(sb, rowIndex, 1, "Code", StyleBold);
            AppendCell(sb, rowIndex, 2, "Account", StyleBold);
            AppendCell(sb, rowIndex, 3, $"Amount ({layout.BaseCurrencyCode})", StyleBold);
            rowIndex++;

            foreach (var row in section.Rows)
            {
                var style = row.IsBold ? StyleBold : StyleDefault;
                var amountStyle = row.IsBold ? StyleBold : StyleCurrency;

                AppendCell(sb, rowIndex, 1, row.Code ?? string.Empty, style);
                AppendCell(sb, rowIndex, 2, Indent(row.Label, row.Depth), style);

                // Currency cell: numeric with a right-aligned format so Excel
                // treats it as a real number, not text.
                AppendNumericCell(sb, rowIndex, 3, row.Amount, amountStyle);
                rowIndex++;
            }

            if (section.SectionTotal is not null && (withGrouping || section.Rows.Count == 0))
            {
                // Subtotal row under the section.
                AppendCell(sb, rowIndex, 1, string.Empty, StyleBold);
                AppendCell(sb, rowIndex, 2, $"Total {section.Title}", StyleBold);
                AppendNumericCell(sb, rowIndex, 3, section.SectionTotal.Value, StyleBold);
                rowIndex++;
            }

            rowIndex++; // blank spacer between sections
        }

        sb.Append("</sheetData>");
        sb.Append("</worksheet>");

        WriteEntry(archive, "xl/worksheets/sheet1.xml", sb.ToString());
    }

    private const int StyleDefault = 0;
    private const int StyleBold = 1;
    private const int StyleCurrency = 3;

    private static string Indent(string label, int depth) =>
        depth <= 0 ? label : new string(' ', depth * 2) + label;

    private static void AppendCell(StringBuilder sb, int row, int col, string value, int style)
    {
        sb.Append("<row r=\"").Append(row).Append("\">");
        sb.Append("<c r=\"").Append(ColRef(col)).Append(row).Append("\" s=\"").Append(style).Append("\" t=\"inlineStr\">");
        sb.Append("<is><t>").Append(XmlEscape(value)).Append("</t></is>");
        sb.Append("</c></row>");
    }

    private static void AppendNumericCell(StringBuilder sb, int row, int col, decimal value, int style)
    {
        sb.Append("<row r=\"").Append(row).Append("\">");
        sb.Append("<c r=\"").Append(ColRef(col)).Append(row).Append("\" s=\"").Append(style).Append("\">");
        sb.Append("<v>").Append(value.ToString("0.00", CultureInfo.InvariantCulture)).Append("</v>");
        sb.Append("</c></row>");
    }

    private static string ColRef(int col) => col switch
    {
        1 => "A",
        2 => "B",
        3 => "C",
        _ => "A"
    };

    private static string XmlEscape(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            sb.Append(ch switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&apos;",
                _ => ch
            });
        }

        return sb.ToString();
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        entryStream.Write(bytes, 0, bytes.Length);
    }
}

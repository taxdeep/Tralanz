using Citus.Accounting.Application.Reports;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Citus.Accounting.Infrastructure.Reports;

/// <summary>
/// Generic report PDF generator over <see cref="ReportExportLayout"/>. Letter
/// page, left-aligned account column, right-aligned currency column, bold
/// section headers and bold subtotal / computed rows. Mirrors the neutral
/// palette of <c>QuestPdfStatementRenderer</c>.
/// </summary>
public sealed class QuestPdfReportRenderer : IReportPdfRenderer
{
    private static readonly string Primary = Colors.Grey.Darken4;
    private static readonly string Muted = Colors.Grey.Darken1;
    private static readonly string Subtle = Colors.Grey.Medium;
    private static readonly string Divider = Colors.Grey.Lighten2;

    public byte[] Render(ReportExportLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        return Document
            .Create(container => container.Page(page =>
            {
                page.Size(PageSizes.Letter);
                page.Margin(44);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(text => text.FontSize(10).FontColor(Primary));

                page.Header().Element(c => ComposeHeader(c, layout));
                page.Content().PaddingVertical(12).Element(c => ComposeBody(c, layout));
                page.Footer().Element(c => ComposeFooter(c, layout));
            }))
            .GeneratePdf();
    }

    private static void ComposeHeader(IContainer container, ReportExportLayout layout)
    {
        container.Column(col =>
        {
            if (!string.IsNullOrWhiteSpace(layout.CompanyName))
            {
                col.Item().Text(layout.CompanyName).FontSize(15).Bold().FontColor(Primary);
            }

            col.Item().PaddingTop(2).Text(layout.ReportTitle).FontSize(13).Bold().FontColor(Muted);

            if (!string.IsNullOrWhiteSpace(layout.Subtitle))
            {
                col.Item().PaddingTop(1).Text(layout.Subtitle!).FontSize(9).FontColor(Subtle);
            }

            col.Item().PaddingTop(8).LineHorizontal(0.75f).LineColor(Primary);
        });
    }

    private static void ComposeBody(IContainer container, ReportExportLayout layout)
    {
        container.Column(col =>
        {
            foreach (var section in layout.Sections)
            {
                col.Item().PaddingTop(10).Text(section.Title).FontSize(11).Bold().FontColor(Primary);

                if (section.Rows.Count == 0)
                {
                    col.Item().PaddingTop(2).Text("No accounts in this section.")
                        .FontSize(9).FontColor(Muted);
                    continue;
                }

                col.Item().PaddingTop(4).Table(table =>
                {
                    table.ColumnsDefinition(cd =>
                    {
                        cd.RelativeColumn(1.1f);   // code
                        cd.RelativeColumn(2f);     // label
                        cd.RelativeColumn(1f);     // amount
                    });

                    table.Header(header =>
                    {
                        var cells = new[] { "Code", "Account", $"Amount ({layout.BaseCurrencyCode})" };
                        var alignRight = new[] { false, false, true };
                        for (var i = 0; i < cells.Length; i++)
                        {
                            var cell = header.Cell().PaddingVertical(5).PaddingHorizontal(4)
                                .BorderBottom(0.75f).BorderColor(Primary);
                            var text = cell.Text(cells[i]).FontSize(8).Bold().FontColor(Subtle).LetterSpacing(0.05f);
                            if (alignRight[i])
                            {
                                text.AlignRight();
                            }
                        }
                    });

                    foreach (var row in section.Rows)
                    {
                        var bold = row.IsBold;
                        var rowStyle = row.IsTotal ? Colors.Grey.Lighten3 : Colors.White;

                        var codeCell = table.Cell().Background(rowStyle).PaddingVertical(4).PaddingHorizontal(4)
                            .BorderBottom(0.25f).BorderColor(Divider);
                        var codeStyle = codeCell.Text(row.Code ?? string.Empty)
                            .FontSize(bold ? 9f : 8.5f)
                            .FontColor(bold ? Primary : Muted);
                        if (bold)
                        {
                            codeStyle.Bold();
                        }

                        var labelCell = table.Cell().Background(rowStyle).PaddingVertical(4)
                            .PaddingLeft(row.Depth * 10 + 4).PaddingRight(4).BorderBottom(0.25f).BorderColor(Divider);
                        var labelText = labelCell.Text(row.Label)
                            .FontSize(bold ? 9.5f : 9f).FontColor(Primary);
                        if (bold)
                        {
                            labelText.Bold();
                        }

                        var amountCell = table.Cell().Background(rowStyle).PaddingVertical(4).PaddingHorizontal(4)
                            .BorderBottom(0.25f).BorderColor(Divider);
                        var amountText = amountCell.Text($"{row.Amount:N2}")
                            .FontSize(bold ? 9.5f : 9f).FontColor(Primary).AlignRight();
                        if (bold)
                        {
                            amountText.Bold();
                        }
                    }
                });

                if (section.SectionTotal is not null)
                {
                    col.Item().PaddingTop(6).AlignRight().Row(row =>
                    {
                        row.RelativeItem().Text($"Total {section.Title}").FontSize(10).Bold().FontColor(Primary);
                        row.AutoItem().Text($"{section.SectionTotal:N2} {layout.BaseCurrencyCode}")
                            .FontSize(10).Bold().FontColor(Primary);
                    });
                }
            }
        });
    }

    private static void ComposeFooter(IContainer container, ReportExportLayout layout)
    {
        container.AlignCenter().Text(text =>
        {
            text.Span($"{layout.CompanyName} · {layout.ReportTitle}")
                .FontSize(8).FontColor(Subtle);
            if (!string.IsNullOrWhiteSpace(layout.Subtitle))
            {
                text.Span($" · {layout.Subtitle} · ").FontSize(8).FontColor(Subtle);
            }
            text.CurrentPageNumber().FontSize(8).FontColor(Subtle);
            text.Span(" / ").FontSize(8).FontColor(Subtle);
            text.TotalPages().FontSize(8).FontColor(Subtle);
        });
    }
}

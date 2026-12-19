using System.Globalization;
using KasirApiService.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Reports;

public static class PdfDocumentStyles
{
    public static readonly CultureInfo IdCulture = CultureInfo.GetCultureInfo("id-ID");

    public const string PrimaryColor = "#0F4C81";
    public const string TextDark = "#1E293B";
    public const string TextMuted = "#64748B";
    public const string BorderColor = "#CBD5E1";
    public const string BorderLight = "#E2E8F0";
    public const string ZebraBg = "#F8FAFC";
    public const string KpiBg = "#F1F5F9";
    public const string TotalBg = "#E2E8F0";
    public const string White = "#FFFFFF";

    static PdfDocumentStyles()
    {
        EnsureLicenseConfigured();
    }

    public static void EnsureLicenseConfigured()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public static string FormatRupiah(decimal value)
    {
        var rounded = Math.Round(value, 0);
        return rounded < 0
            ? $"-Rp {Math.Abs(rounded).ToString("N0", IdCulture)}"
            : $"Rp {rounded.ToString("N0", IdCulture)}";
    }

    public static string FormatQty(decimal value) =>
        value % 1 == 0
            ? value.ToString("N0", IdCulture)
            : value.ToString("N2", IdCulture);

    public static string FormatInt(int value) => value.ToString("N0", IdCulture);

    public static string FormatDate(DateTime dt) => dt.ToString("dd/MM/yyyy", IdCulture);

    public static string FormatDateLong(DateTime dt) => dt.ToString("dd MMM yyyy", IdCulture);

    public static string FormatTimestamp(DateTime dt) => dt.ToString("dd MMM yyyy HH:mm", IdCulture);

    public static string GetMonogram(string companyName)
    {
        if (string.IsNullOrWhiteSpace(companyName)) return "SP";
        var parts = companyName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        var s = parts[0].Trim();
        return s.Length >= 2 ? s[..2].ToUpperInvariant() : s.ToUpperInvariant();
    }

    public static void ComposeHeader(
        IContainer container,
        CompanyProfileDto company,
        string judulLaporan,
        string periodeLabel,
        string? scopeLabel)
    {
        container.Column(col =>
        {
            col.Item().PaddingBottom(6).Row(row =>
            {
                // Logo atau Monogram Inisial
                if (company.LogoBytes is { Length: > 0 })
                {
                    row.ConstantItem(38).Height(38).AlignMiddle().AlignCenter()
                        .Image(company.LogoBytes).FitArea();
                }
                else
                {
                    row.ConstantItem(38).Height(38).Background(PrimaryColor).AlignMiddle().AlignCenter()
                        .Text(GetMonogram(company.Name))
                        .FontSize(13).Bold().FontColor(White);
                }

                row.ConstantItem(10);

                // Identitas Perusahaan
                row.RelativeItem().AlignMiddle().Column(info =>
                {
                    info.Item().Text(string.IsNullOrWhiteSpace(company.Name) ? "SIMPOS BackOffice" : company.Name)
                        .FontSize(12).Bold().FontColor(PrimaryColor);

                    if (!string.IsNullOrWhiteSpace(company.Address))
                        info.Item().Text(company.Address).FontSize(7.2f).FontColor(TextMuted);

                    if (!string.IsNullOrWhiteSpace(company.Phone))
                        info.Item().Text($"Telp: {company.Phone}").FontSize(7.2f).FontColor(TextMuted);
                });

                // Judul & Periode di kanan
                row.ConstantItem(285).AlignMiddle().Column(right =>
                {
                    right.Item().AlignRight().Text(judulLaporan)
                        .FontSize(11.5f).Bold().FontColor(TextDark);
                    right.Item().AlignRight().Text(periodeLabel)
                        .FontSize(7.8f).SemiBold().FontColor(PrimaryColor);
                    if (!string.IsNullOrWhiteSpace(scopeLabel))
                    {
                        right.Item().AlignRight().Text(scopeLabel)
                            .FontSize(6.8f).FontColor(TextMuted);
                    }
                });
            });

            col.Item().LineHorizontal(1.2f).LineColor(PrimaryColor);
            col.Item().Height(8);
        });
    }

    public static void ComposeKpiStrip(IContainer container, IReadOnlyList<ReportPdfKpiDto> kpis)
    {
        if (kpis.Count == 0) return;

        container.PaddingBottom(10).Row(row =>
        {
            for (int i = 0; i < kpis.Count; i++)
            {
                if (i > 0) row.ConstantItem(6);
                var kpi = kpis[i];
                row.RelativeItem()
                    .Border(0.75f).BorderColor(BorderColor)
                    .Background(KpiBg)
                    .PaddingVertical(6).PaddingHorizontal(8)
                    .Column(c =>
                    {
                        c.Item().Text(kpi.Title).FontSize(6.6f).SemiBold().FontColor(TextMuted);
                        c.Item().PaddingTop(1).Text(kpi.Value).FontSize(9.8f).Bold().FontColor(TextDark);
                        if (!string.IsNullOrWhiteSpace(kpi.Subtitle))
                            c.Item().PaddingTop(1).Text(kpi.Subtitle).FontSize(6.2f).FontColor(TextMuted);
                    });
            }
        });
    }

    public static void ComposeFooter(IContainer container, string dicetakOleh, DateTime waktuCetak)
    {
        container.Column(col =>
        {
            col.Item().LineHorizontal(0.6f).LineColor(BorderColor);
            col.Item().PaddingTop(4).Row(row =>
            {
                var user = string.IsNullOrWhiteSpace(dicetakOleh) ? "System" : dicetakOleh;
                row.RelativeItem().AlignLeft()
                    .Text($"Dicetak oleh {user} pada {FormatTimestamp(waktuCetak)}")
                    .FontSize(6.8f).FontColor(TextMuted);

                row.ConstantItem(130).AlignRight().Text(text =>
                {
                    text.DefaultTextStyle(x => x.FontSize(6.8f).FontColor(TextMuted));
                    text.Span("Halaman ");
                    text.CurrentPageNumber().SemiBold();
                    text.Span(" dari ");
                    text.TotalPages().SemiBold();
                });
            });
        });
    }

    public static IContainer AlignCell(IContainer container, PdfCellAlign align) => align switch
    {
        PdfCellAlign.Center => container.AlignCenter(),
        PdfCellAlign.Right => container.AlignRight(),
        _ => container.AlignLeft()
    };
}

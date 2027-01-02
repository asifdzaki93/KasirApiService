using System.Globalization;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Core.Reports;

public sealed record DocStoreInfo(
    string StoreName,
    string Address,
    string Phone,
    string Header1 = "",
    string Footer1 = "",
    string Footer2 = "",
    byte[]? LogoBytes = null);

public sealed record DocLineItem(
    string Kode,
    string Nama,
    decimal Qty,
    string Satuan,
    decimal Harga,
    decimal Diskon,
    decimal Subtotal,
    string Keterangan = "");

public sealed record SalesInvoicePdfModel(
    DocStoreInfo Store,
    string Notrans,
    string Tanggal,
    string Jam,
    string Kasir,
    string Pelanggan,
    string AlamatPelanggan,
    string CaraBayar,
    IReadOnlyList<DocLineItem> Items,
    decimal Subtotal,
    decimal Diskon,
    decimal Potongan,
    decimal BiayaLain,
    decimal BiayaAdmin,
    decimal GrandTotal,
    decimal Dibayar,
    decimal Voucher,
    decimal Poin,
    decimal Kartu,
    string JenisKartu,
    decimal Kredit,
    decimal Kembalian,
    string? Paper = "a4",
    decimal PpnPersen = 0m,
    decimal PpnNominal = 0m,
    decimal PembulatanNominal = 0m,
    decimal AdminKartuNilai = 0m,
    decimal AdminKartuPersen = 0m,
    string? NamaBank = null);

public sealed class SalesInvoicePdfDocument(SalesInvoicePdfModel model) : IDocument
{
    private static readonly CultureInfo Id = CultureInfo.GetCultureInfo("id-ID");
    private const string Accent = "#0F2942";
    private const string Border = "#CBD5E1";
    private const string SoftBg = "#F1F5F9";

    public static void ComposeDocHeader(
        IContainer container,
        DocStoreInfo store,
        string docTitle,
        string line1,
        string line2,
        bool tiny)
    {
        if (tiny)
        {
            container.Column(col =>
            {
                col.Item().Row(row =>
                {
                    if (store.LogoBytes is { Length: > 0 })
                    {
                        row.ConstantItem(22).Height(22).AlignMiddle().AlignCenter().Image(store.LogoBytes).FitArea();
                        row.ConstantItem(6);
                    }
                    row.RelativeItem(1.5f).Column(left =>
                    {
                        left.Item().Text(store.StoreName).Bold().FontSize(8.8f).FontColor(PdfDocumentStyles.PrimaryColor);
                        if (!string.IsNullOrWhiteSpace(store.Address))
                            left.Item().Text(store.Address).FontSize(6f).FontColor(PdfDocumentStyles.TextMuted);
                    });
                    row.RelativeItem(1f).AlignRight().Column(right =>
                    {
                        right.Item().Text(docTitle).Bold().FontSize(8f).FontColor(PdfDocumentStyles.PrimaryColor);
                        right.Item().Text(line1).Bold().FontSize(7.1f);
                        if (!string.IsNullOrWhiteSpace(line2))
                            right.Item().Text(line2).FontSize(6.2f).FontColor(PdfDocumentStyles.TextMuted);
                    });
                });
                col.Item().PaddingVertical(3).LineHorizontal(1f).LineColor(PdfDocumentStyles.PrimaryColor);
            });
            return;
        }

        var profile = new KasirApiService.Core.Models.CompanyProfileDto(store.StoreName, store.Address, store.Phone, store.LogoBytes);
        PdfDocumentStyles.ComposeHeader(container, profile, docTitle, line1, line2);
    }

    public DocumentMetadata GetMetadata() => new() { Title = $"Faktur Penjualan {model.Notrans}", Author = "SIMPOS" };

    public void Compose(IDocumentContainer container)
    {
        var (pageSize, compact, _) = DocumentPaperHelper.Resolve(model.Paper);
        bool tiny = string.Equals(model.Paper, "quarter-letter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(model.Paper, "1/4 letter", StringComparison.OrdinalIgnoreCase);
        float marginMm = tiny ? 5f : (compact ? 8f : 12f);
        float baseFs = tiny ? 6.8f : (compact ? 8f : 9.2f);
        string Money(decimal v) => v.ToString("N0", Id);

        container.Page(page =>
        {
            page.Size(pageSize);
            page.Margin(marginMm, Unit.Millimetre);
            page.DefaultTextStyle(x => x.FontSize(baseFs).FontColor("#0F172A"));

            page.Header().Column(col =>
            {
                col.Item().Element(h => ComposeDocHeader(h, model.Store, "FAKTUR PENJUALAN", $"No. {model.Notrans}", $"Tgl: {model.Tanggal} {model.Jam}".Trim(), tiny));

                col.Item().PaddingBottom(4).Row(r =>
                {
                    r.RelativeItem().Text(t =>
                    {
                        t.Span("Pelanggan: ").SemiBold();
                        t.Span(model.Pelanggan);
                        if (!string.IsNullOrWhiteSpace(model.AlamatPelanggan) && !tiny)
                            t.Span($"  ({model.AlamatPelanggan})").FontColor("#475569");
                    });
                    r.RelativeItem().AlignRight().Text(t =>
                    {
                        t.Span("Kasir: ").SemiBold();
                        t.Span(model.Kasir);
                        t.Span($"  |  {model.CaraBayar}").FontColor("#475569");
                    });
                });
            });

            page.Content().Column(col =>
            {
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(tiny ? 14 : 22);
                        if (!tiny) c.RelativeColumn(1.1f);
                        c.RelativeColumn(tiny ? 3.2f : 2.8f);
                        c.RelativeColumn(0.9f);
                        c.RelativeColumn(1.1f);
                        if (!tiny) c.RelativeColumn(0.9f);
                        c.RelativeColumn(1.2f);
                    });

                    table.Header(h =>
                    {
                        static IContainer HeadCell(IContainer c) => c.Background(SoftBg).BorderBottom(0.8f).BorderColor(Border).PaddingVertical(3).PaddingHorizontal(3);
                        h.Cell().Element(HeadCell).Text("No").Bold();
                        if (!tiny) h.Cell().Element(HeadCell).Text("Kode").Bold();
                        h.Cell().Element(HeadCell).Text("Nama Barang").Bold();
                        h.Cell().Element(HeadCell).AlignRight().Text("Qty").Bold();
                        h.Cell().Element(HeadCell).AlignRight().Text("Harga").Bold();
                        if (!tiny) h.Cell().Element(HeadCell).AlignRight().Text("Diskon").Bold();
                        h.Cell().Element(HeadCell).AlignRight().Text("Subtotal").Bold();
                    });

                    int idx = 1;
                    foreach (var it in model.Items)
                    {
                        IContainer DataCell(IContainer c) => c.BorderBottom(0.4f).BorderColor("#E2E8F0").PaddingVertical(tiny ? 1.5f : 2.5f).PaddingHorizontal(3);
                        table.Cell().Element(DataCell).Text($"{idx++}");
                        if (!tiny) table.Cell().Element(DataCell).Text(it.Kode).FontColor("#475569");
                        table.Cell().Element(DataCell).Text(it.Nama);
                        table.Cell().Element(DataCell).AlignRight().Text($"{it.Qty:0.##} {it.Satuan}");
                        table.Cell().Element(DataCell).AlignRight().Text(Money(it.Harga));
                        if (!tiny) table.Cell().Element(DataCell).AlignRight().Text(it.Diskon > 0 ? $"-{Money(it.Diskon)}" : "-");
                        table.Cell().Element(DataCell).AlignRight().Text(Money(it.Subtotal)).SemiBold();
                    }
                });

                col.Item().PaddingTop(6).Row(row =>
                {
                    row.RelativeItem(1.3f).Column(left =>
                    {
                        if (!tiny)
                        {
                            left.Item().Border(0.5f).BorderColor(Border).Background(SoftBg).Padding(5).Text(t =>
                            {
                                t.Span("Terbilang: ").Bold();
                                t.Span(DocumentPaperHelper.ToTerbilang(model.GrandTotal)).Italic();
                            });
                        }
                        if (!string.IsNullOrWhiteSpace(model.Store.Footer1))
                            left.Item().PaddingTop(4).Text(model.Store.Footer1).FontSize(baseFs - 0.5f).FontColor("#475569");
                        if (!string.IsNullOrWhiteSpace(model.Store.Footer2))
                            left.Item().Text(model.Store.Footer2).FontSize(baseFs - 0.5f).FontColor("#475569");
                    });

                    row.ConstantItem(tiny ? 6 : 14);

                    row.RelativeItem(1f).Column(tot =>
                    {
                        void SumRow(string l, string v, bool bold = false)
                        {
                            tot.Item().Row(r =>
                            {
                                var lt = r.RelativeItem().Text(l);
                                var vt = r.RelativeItem().AlignRight().Text(v);
                                if (bold) { lt.Bold().FontSize(baseFs + 0.8f); vt.Bold().FontSize(baseFs + 0.8f).FontColor(Accent); }
                            });
                        }

                        SumRow("Subtotal", Money(model.Subtotal));
                        if (model.Diskon > 0) SumRow("Diskon", $"-{Money(model.Diskon)}");
                        if (model.Potongan > 0) SumRow("Potongan", $"-{Money(model.Potongan)}");
                        if (model.PpnNominal > 0) SumRow($"PPN ({model.PpnPersen:0.##}%)", Money(model.PpnNominal));
                        if (model.BiayaLain > 0) SumRow("Biaya Lain", Money(model.BiayaLain));
                        if (model.BiayaAdmin > 0) SumRow("Biaya Admin Kredit", Money(model.BiayaAdmin));
                        if (model.AdminKartuNilai > 0)
                        {
                            var bankParts = new List<string>(2);
                            if (!string.IsNullOrWhiteSpace(model.NamaBank)) bankParts.Add(model.NamaBank.Trim());
                            if (model.AdminKartuPersen > 0) bankParts.Add($"{model.AdminKartuPersen.ToString("0.##", Id)}%");
                            var adminLabel = bankParts.Count > 0 ? $"Admin Bank ({string.Join(" ", bankParts)})" : "Admin Bank";
                            SumRow(adminLabel, Money(model.AdminKartuNilai));
                        }
                        if (model.PembulatanNominal != 0)
                            SumRow("Pembulatan", model.PembulatanNominal > 0 ? $"+{Money(model.PembulatanNominal)}" : $"-{Money(Math.Abs(model.PembulatanNominal))}");
                        tot.Item().PaddingVertical(2).LineHorizontal(0.8f).LineColor(Accent);
                        SumRow("GRAND TOTAL", $"Rp {Money(model.GrandTotal)}", bold: true);
                        if (model.Dibayar > 0) SumRow("Bayar Tunai", Money(model.Dibayar));
                        if (model.Voucher > 0) SumRow("Voucher", Money(model.Voucher));
                        if (model.Poin > 0) SumRow("Poin", Money(model.Poin));
                        if (model.Kartu > 0)
                        {
                            var jenis = string.IsNullOrWhiteSpace(model.JenisKartu) ? "Kartu" : model.JenisKartu.Trim();
                            var payLabel = string.IsNullOrWhiteSpace(model.NamaBank)
                                ? (string.IsNullOrWhiteSpace(model.JenisKartu) ? "Kartu/QRIS" : jenis)
                                : $"{jenis} ({model.NamaBank.Trim()})";
                            SumRow(payLabel, Money(model.Kartu));
                        }
                        if (model.Kredit > 0) SumRow("Sisa Kredit", Money(model.Kredit));
                        else SumRow("Kembali", Money(model.Kembalian));
                    });
                });

                if (!tiny)
                {
                    col.Item().PaddingTop(14).Row(sig =>
                    {
                        sig.RelativeItem().AlignCenter().Column(c =>
                        {
                            c.Item().AlignCenter().Text("Penerima / Pembeli").FontSize(baseFs - 0.5f);
                            c.Item().Height(28);
                            c.Item().AlignCenter().Text("( ___________________ )").FontColor("#64748B");
                        });
                        sig.RelativeItem().AlignCenter().Column(c =>
                        {
                            c.Item().AlignCenter().Text("Hormat Kami, Kasir").FontSize(baseFs - 0.5f);
                            c.Item().Height(28);
                            c.Item().AlignCenter().Text($"( {model.Kasir} )").FontColor("#334155");
                        });
                    });
                }
            });

            page.Footer().AlignRight().Text(x =>
            {
                x.Span("Halaman ").FontSize(7).FontColor("#64748B");
                x.CurrentPageNumber().FontSize(7).FontColor("#64748B");
                x.Span(" / ").FontSize(7).FontColor("#64748B");
                x.TotalPages().FontSize(7).FontColor("#64748B");
            });
        });
    }
}

public sealed record DeliveryNotePdfModel(
    DocStoreInfo Store,
    string Notrans,
    string Tanggal,
    string Pelanggan,
    string AlamatPelanggan,
    string TeleponPelanggan,
    string Kasir,
    IReadOnlyList<DocLineItem> Items,
    string Catatan,
    string? Paper = "a4");

public sealed class DeliveryNotePdfDocument(DeliveryNotePdfModel model) : IDocument
{
    private const string Accent = "#0F2942";
    private const string Border = "#CBD5E1";
    private const string SoftBg = "#F1F5F9";

    public DocumentMetadata GetMetadata() => new() { Title = $"Surat Jalan {model.Notrans}", Author = "SIMPOS" };

    public void Compose(IDocumentContainer container)
    {
        var (pageSize, compact, _) = DocumentPaperHelper.Resolve(model.Paper);
        float marginMm = compact ? 8f : 12f;
        float baseFs = compact ? 8.2f : 9.5f;

        container.Page(page =>
        {
            page.Size(pageSize);
            page.Margin(marginMm, Unit.Millimetre);
            page.DefaultTextStyle(x => x.FontSize(baseFs).FontColor("#0F172A"));

            page.Header().Column(col =>
            {
                col.Item().Element(h => SalesInvoicePdfDocument.ComposeDocHeader(h, model.Store, "SURAT JALAN", $"No. {model.Notrans}", $"Tanggal: {model.Tanggal}", false));

                col.Item().Border(0.5f).BorderColor(Border).Background(SoftBg).Padding(6).Row(r =>
                {
                    r.RelativeItem(1.5f).Column(c =>
                    {
                        c.Item().Text(t => { t.Span("Kepada Yth: ").SemiBold(); t.Span(model.Pelanggan).Bold(); });
                        if (!string.IsNullOrWhiteSpace(model.AlamatPelanggan))
                            c.Item().Text($"Alamat: {model.AlamatPelanggan}").FontSize(baseFs - 0.6f).FontColor("#334155");
                    });
                    r.RelativeItem(1f).AlignRight().Column(c =>
                    {
                        if (!string.IsNullOrWhiteSpace(model.TeleponPelanggan))
                            c.Item().Text($"Telp: {model.TeleponPelanggan}");
                        c.Item().Text($"Petugas: {model.Kasir}").FontSize(baseFs - 0.6f).FontColor("#475569");
                    });
                });
                col.Item().Height(6);
            });

            page.Content().Column(col =>
            {
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(24);
                        c.RelativeColumn(1.2f);
                        c.RelativeColumn(3.2f);
                        c.RelativeColumn(0.9f);
                        c.RelativeColumn(0.8f);
                        c.RelativeColumn(1.4f);
                    });

                    table.Header(h =>
                    {
                        static IContainer HeadCell(IContainer c) => c.Background(SoftBg).Border(0.6f).BorderColor(Border).Padding(4);
                        h.Cell().Element(HeadCell).Text("No").Bold();
                        h.Cell().Element(HeadCell).Text("Kode").Bold();
                        h.Cell().Element(HeadCell).Text("Nama Barang").Bold();
                        h.Cell().Element(HeadCell).AlignRight().Text("Qty").Bold();
                        h.Cell().Element(HeadCell).Text("Satuan").Bold();
                        h.Cell().Element(HeadCell).Text("Cek / Ket.").Bold();
                    });

                    int idx = 1;
                    foreach (var it in model.Items)
                    {
                        static IContainer DataCell(IContainer c) => c.BorderBottom(0.5f).BorderColor("#E2E8F0").BorderLeft(0.3f).BorderRight(0.3f).Padding(3.5f);
                        table.Cell().Element(DataCell).Text($"{idx++}");
                        table.Cell().Element(DataCell).Text(it.Kode).FontColor("#475569");
                        table.Cell().Element(DataCell).Text(it.Nama).SemiBold();
                        table.Cell().Element(DataCell).AlignRight().Text($"{it.Qty:0.##}").Bold();
                        table.Cell().Element(DataCell).Text(it.Satuan);
                        table.Cell().Element(DataCell).Text(string.IsNullOrWhiteSpace(it.Keterangan) ? "[  ]" : it.Keterangan).FontColor("#64748B");
                    }
                });

                col.Item().PaddingTop(6).Text(t =>
                {
                    t.Span($"Total: {model.Items.Count} jenis barang  |  Total Qty: {model.Items.Sum(x => x.Qty):0.##}").SemiBold();
                });

                if (!string.IsNullOrWhiteSpace(model.Catatan))
                    col.Item().PaddingTop(4).Text($"Catatan: {model.Catatan}").FontColor("#334155");

                col.Item().PaddingTop(16).Row(sig =>
                {
                    void SigBox(string title, string foot)
                    {
                        sig.RelativeItem().AlignCenter().Column(c =>
                        {
                            c.Item().AlignCenter().Text(title).SemiBold().FontSize(baseFs - 0.4f);
                            c.Item().Height(36);
                            c.Item().AlignCenter().Text(foot).FontColor("#475569");
                        });
                    }
                    SigBox("Hormat Kami", $"( {model.Kasir} )");
                    SigBox("Pengirim / Kurir", "( _________________ )");
                    SigBox("Penerima Barang", "( _________________ )");
                });
            });
        });
    }
}

public sealed record SalesReturnPdfModel(
    DocStoreInfo Store,
    string NoRetur,
    string RefFaktur,
    string Tanggal,
    string Kasir,
    string Pelanggan,
    string Metode,
    IReadOnlyList<DocLineItem> Items,
    decimal TotalRetur,
    string Catatan,
    string? Paper = "a4");

public sealed class SalesReturnPdfDocument(SalesReturnPdfModel model) : IDocument
{
    private static readonly CultureInfo Id = CultureInfo.GetCultureInfo("id-ID");
    private const string Accent = "#991B1B";
    private const string Border = "#CBD5E1";
    private const string SoftBg = "#FEF2F2";

    public DocumentMetadata GetMetadata() => new() { Title = $"Retur Penjualan {model.NoRetur}", Author = "SIMPOS" };

    public void Compose(IDocumentContainer container)
    {
        var (pageSize, compact, _) = DocumentPaperHelper.Resolve(model.Paper);
        float marginMm = compact ? 8f : 12f;
        float baseFs = compact ? 8.2f : 9.3f;
        string Money(decimal v) => v.ToString("N0", Id);

        container.Page(page =>
        {
            page.Size(pageSize);
            page.Margin(marginMm, Unit.Millimetre);
            page.DefaultTextStyle(x => x.FontSize(baseFs).FontColor("#0F172A"));

            page.Header().Column(col =>
            {
                col.Item().Element(h => SalesInvoicePdfDocument.ComposeDocHeader(h, model.Store, "BUKTI RETUR PENJUALAN", $"No. Retur: {model.NoRetur}", $"Ref. Faktur: {model.RefFaktur}", false));

                col.Item().PaddingBottom(6).Row(r =>
                {
                    r.RelativeItem().Text($"Pelanggan: {model.Pelanggan}  |  Metode: {model.Metode}");
                    r.RelativeItem().AlignRight().Text($"Tanggal: {model.Tanggal}  |  Kasir: {model.Kasir}");
                });
            });

            page.Content().Column(col =>
            {
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(22);
                        c.RelativeColumn(1.1f);
                        c.RelativeColumn(2.8f);
                        c.RelativeColumn(0.9f);
                        c.RelativeColumn(1.1f);
                        c.RelativeColumn(1.2f);
                    });

                    table.Header(h =>
                    {
                        static IContainer HeadCell(IContainer c) => c.Background(SoftBg).BorderBottom(0.8f).BorderColor(Border).Padding(4);
                        h.Cell().Element(HeadCell).Text("No").Bold();
                        h.Cell().Element(HeadCell).Text("Kode").Bold();
                        h.Cell().Element(HeadCell).Text("Nama Barang").Bold();
                        h.Cell().Element(HeadCell).AlignRight().Text("Qty").Bold();
                        h.Cell().Element(HeadCell).AlignRight().Text("Harga").Bold();
                        h.Cell().Element(HeadCell).AlignRight().Text("Subtotal").Bold();
                    });

                    int idx = 1;
                    foreach (var it in model.Items)
                    {
                        static IContainer DataCell(IContainer c) => c.BorderBottom(0.4f).BorderColor("#E2E8F0").Padding(3);
                        table.Cell().Element(DataCell).Text($"{idx++}");
                        table.Cell().Element(DataCell).Text(it.Kode).FontColor("#475569");
                        table.Cell().Element(DataCell).Text(it.Nama);
                        table.Cell().Element(DataCell).AlignRight().Text($"{it.Qty:0.##} {it.Satuan}");
                        table.Cell().Element(DataCell).AlignRight().Text(Money(it.Harga));
                        table.Cell().Element(DataCell).AlignRight().Text(Money(it.Subtotal)).SemiBold();
                    }
                });

                col.Item().PaddingTop(8).Row(r =>
                {
                    r.RelativeItem(1.4f).Text($"Catatan: {(string.IsNullOrWhiteSpace(model.Catatan) ? "-" : model.Catatan)}").FontColor("#475569");
                    r.RelativeItem(1f).AlignRight().Text($"TOTAL RETUR: Rp {Money(model.TotalRetur)}").Bold().FontSize(baseFs + 1.5f).FontColor(Accent);
                });

                col.Item().PaddingTop(16).Row(sig =>
                {
                    sig.RelativeItem().AlignCenter().Column(c =>
                    {
                        c.Item().AlignCenter().Text("Pelanggan").SemiBold();
                        c.Item().Height(30);
                        c.Item().AlignCenter().Text("( _________________ )").FontColor("#64748B");
                    });
                    sig.RelativeItem().AlignCenter().Column(c =>
                    {
                        c.Item().AlignCenter().Text("Petugas / Kasir").SemiBold();
                        c.Item().Height(30);
                        c.Item().AlignCenter().Text($"( {model.Kasir} )");
                    });
                });
            });
        });
    }
}

public sealed record DepositDenomRow(decimal Nominal, int Qty, decimal Subtotal, string Keterangan);

public sealed record CashierDepositPdfModel(
    DocStoreInfo Store,
    string Notrans,
    string Kasir,
    string Tanggal,
    decimal SaldoAwal,
    decimal TotalTrans,
    decimal TotalRetur,
    decimal TotalTunaiFisik,
    decimal TotalPengeluaran,
    decimal ExpectedDrawer,
    decimal Selisih,
    decimal TotalKredit,
    decimal TotalVoucher,
    decimal TotalKartuKredit,
    decimal TotalDebetQris,
    decimal TotalPoin,
    string Catatan,
    IReadOnlyList<DepositDenomRow> TunaiRows,
    IReadOnlyList<DepositDenomRow> KeluarRows,
    decimal TotalAdminKartu = 0m,
    decimal TotalQris = 0m);

public sealed class CashierDepositPdfDocument(CashierDepositPdfModel model) : IDocument
{
    private static readonly CultureInfo Id = CultureInfo.GetCultureInfo("id-ID");
    private const string Accent = "#0F2942";
    private const string Border = "#CBD5E1";
    private const string SoftBg = "#F1F5F9";

    public DocumentMetadata GetMetadata() => new() { Title = $"Laporan Setoran Kasir {model.Notrans}", Author = "SIMPOS" };

    public void Compose(IDocumentContainer container)
    {
        string Money(decimal v) => v.ToString("N0", Id);

        container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(14, Unit.Millimetre);
            page.DefaultTextStyle(x => x.FontSize(9.5f).FontColor("#0F172A"));

            page.Header().Element(h =>
                SalesInvoicePdfDocument.ComposeDocHeader(h, model.Store, "LAPORAN SETORAN KASIR", $"No. Setor: {model.Notrans}", $"Kasir: {model.Kasir}  |  {model.Tanggal}", false));

            page.Content().Column(col =>
            {
                col.Item().Row(r =>
                {
                    r.RelativeItem(1.1f).Column(left =>
                    {
                        left.Item().PaddingBottom(4).Text("Rincian Uang Fisik (Cash Drawer)").Bold().FontColor(Accent);
                        left.Item().Table(t =>
                        {
                            t.ColumnsDefinition(c => { c.RelativeColumn(1.4f); c.RelativeColumn(0.8f); c.RelativeColumn(1.2f); });
                            t.Header(h =>
                            {
                                static IContainer HC(IContainer c) => c.Background(SoftBg).BorderBottom(0.6f).BorderColor(Border).Padding(3);
                                h.Cell().Element(HC).Text("Pecahan").Bold();
                                h.Cell().Element(HC).AlignRight().Text("Lembar").Bold();
                                h.Cell().Element(HC).AlignRight().Text("Subtotal").Bold();
                            });
                            foreach (var d in model.TunaiRows.Where(x => x.Qty > 0))
                            {
                                static IContainer DC(IContainer c) => c.BorderBottom(0.3f).BorderColor("#E2E8F0").Padding(2.5f);
                                t.Cell().Element(DC).Text($"Rp {Money(d.Nominal)}");
                                t.Cell().Element(DC).AlignRight().Text($"{d.Qty}");
                                t.Cell().Element(DC).AlignRight().Text(Money(d.Subtotal));
                            }
                        });
                        left.Item().PaddingTop(4).AlignRight().Text($"Total Tunai Fisik: Rp {Money(model.TotalTunaiFisik)}").Bold();

                        if (model.KeluarRows.Any(x => x.Subtotal > 0))
                        {
                            left.Item().PaddingTop(10).PaddingBottom(4).Text("Pengeluaran Kasir").Bold().FontColor(Accent);
                            foreach (var k in model.KeluarRows.Where(x => x.Subtotal > 0))
                            {
                                left.Item().Row(er =>
                                {
                                    er.RelativeItem().Text(string.IsNullOrWhiteSpace(k.Keterangan) ? "Pengeluaran" : k.Keterangan);
                                    er.RelativeItem().AlignRight().Text($"Rp {Money(k.Subtotal)}");
                                });
                            }
                            left.Item().PaddingTop(2).AlignRight().Text($"Total Pengeluaran: Rp {Money(model.TotalPengeluaran)}").SemiBold();
                        }
                    });

                    r.ConstantItem(18);

                    r.RelativeItem(1f).Column(right =>
                    {
                        right.Item().PaddingBottom(4).Text("Rekonsiliasi Shift").Bold().FontColor(Accent);
                        void Kv(string k, string v, bool bold = false)
                        {
                            right.Item().BorderBottom(0.3f).BorderColor("#E2E8F0").PaddingVertical(3).Row(rr =>
                            {
                                var a = rr.RelativeItem().Text(k);
                                var b = rr.RelativeItem().AlignRight().Text(v);
                                if (bold) { a.Bold(); b.Bold().FontColor(Accent); }
                            });
                        }
                        Kv("Modal Awal", $"Rp {Money(model.SaldoAwal)}");
                        Kv("Penjualan Total", $"Rp {Money(model.TotalTrans)}");
                        Kv("Retur Penjualan", $"Rp {Money(model.TotalRetur)}");
                        Kv("Pengeluaran Kasir", $"Rp {Money(model.TotalPengeluaran)}");
                        Kv("Target Kas di Laci", $"Rp {Money(model.ExpectedDrawer)}", true);
                        Kv("Uang Fisik Disetor", $"Rp {Money(model.TotalTunaiFisik)}", true);
                        Kv("Selisih", $"Rp {Money(model.Selisih)}", true);

                        right.Item().PaddingTop(10).PaddingBottom(4).Text("Pembayaran Non-Tunai").Bold().FontColor(Accent);
                        Kv("Kartu Kredit", $"Rp {Money(model.TotalKartuKredit)}");
                        Kv("Debet / QRIS", $"Rp {Money(model.TotalDebetQris)}");
                        if (model.TotalQris > 0m)
                            Kv("  └ Porsi QRIS", $"Rp {Money(model.TotalQris)}");
                        if (model.TotalAdminKartu > 0m)
                            Kv("  └ Termasuk Admin Bank", $"Rp {Money(model.TotalAdminKartu)}");
                        Kv("Penjualan Kredit", $"Rp {Money(model.TotalKredit)}");
                        Kv("Voucher", $"Rp {Money(model.TotalVoucher)}");
                        Kv("Penukaran Poin", $"Rp {Money(model.TotalPoin)}");
                    });
                });

                if (!string.IsNullOrWhiteSpace(model.Catatan))
                    col.Item().PaddingTop(12).Border(0.5f).BorderColor(Border).Background(SoftBg).Padding(6).Text($"Catatan: {model.Catatan}");

                col.Item().PaddingTop(28).Row(sig =>
                {
                    sig.RelativeItem().AlignCenter().Column(c =>
                    {
                        c.Item().AlignCenter().Text("Kasir yang Menyetor").SemiBold();
                        c.Item().Height(40);
                        c.Item().AlignCenter().Text($"( {model.Kasir} )");
                    });
                    sig.RelativeItem().AlignCenter().Column(c =>
                    {
                        c.Item().AlignCenter().Text("Supervisor / Penerima").SemiBold();
                        c.Item().Height(40);
                        c.Item().AlignCenter().Text("( ___________________ )");
                    });
                });
            });
        });
    }
}


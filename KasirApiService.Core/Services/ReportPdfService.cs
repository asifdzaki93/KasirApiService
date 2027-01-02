using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Reports;
using QuestPDF.Fluent;

namespace KasirApiService.Core.Services;

public sealed class ReportPdfService
{
    private readonly IFirebirdDbFactory _db;
    private readonly ReportService _reports;
    private readonly CompanyProfileService _profiles;

    public ReportPdfService(IFirebirdDbFactory db, ReportService reports, CompanyProfileService profiles)
    {
        _db = db;
        _reports = reports;
        _profiles = profiles;
        PdfDocumentStyles.EnsureLicenseConfigured();
    }

    public async Task<(byte[] Bytes, string FileName)> BuildSalesDetailPdfAsync(
        DateTime? from,
        DateTime? to,
        string? divisi,
        string? kelompok,
        string? q,
        string printedBy)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var dTo = (to ?? DateTime.Today).Date;
        var dFrom = (from ?? dTo.AddDays(-29)).Date;
        if (dTo < dFrom) (dFrom, dTo) = (dTo, dFrom);
        var dToNext = dTo.AddDays(1);

        var divFilter = string.IsNullOrWhiteSpace(divisi) ? null : divisi.Trim();
        var kelFilter = string.IsNullOrWhiteSpace(kelompok) ? null : kelompok.Trim();
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();

        var company = await LoadCompanyProfileAsync(conn);

        // Single-pass lookup tables (hindari LEFT JOIN BARANG pada Firebird 2.5 composite PK)
        var itemMap = new Dictionary<string, (string Nama, string Satuan, string Barcode, string Barcode2, string DivKode, string KelKode)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await conn.QueryAsync<dynamic>("""
            SELECT TRIM(KODE_BARANG) AS KODE,
                   TRIM(NAMA_BARANG) AS NAMA,
                   TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                   TRIM(BARCODE) AS BARCODE,
                   TRIM(BARCODE2) AS BARCODE2,
                   TRIM(DIVISI) AS DIVISI,
                   TRIM(KELOMPOK) AS KELOMPOK
            FROM BARANG
            """))
        {
            string k = Convert.ToString(b.KODE)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(k)) continue;
            string sat = Convert.ToString(b.SATUAN)?.Trim() ?? "PCS";
            if (string.IsNullOrEmpty(sat)) sat = "PCS";
            itemMap[k] = (
                Convert.ToString(b.NAMA)?.Trim() ?? k,
                sat,
                Convert.ToString(b.BARCODE)?.Trim() ?? string.Empty,
                Convert.ToString(b.BARCODE2)?.Trim() ?? string.Empty,
                Convert.ToString(b.DIVISI)?.Trim() ?? string.Empty,
                Convert.ToString(b.KELOMPOK)?.Trim() ?? string.Empty);
        }

        var divMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_DIVISI) AS KODE, TRIM(NAMA_DIVISI) AS NAMA FROM DIVISI"))
        {
            string k = Convert.ToString(d.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) divMap[k] = Convert.ToString(d.NAMA)?.Trim() ?? k;
        }

        var kelMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_KELOMPOK) AS KODE, TRIM(NAMA_KELOMPOK) AS NAMA FROM KELOMPOK"))
        {
            string k = Convert.ToString(g.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) kelMap[k] = Convert.ToString(g.NAMA)?.Trim() ?? k;
        }

        var headerMap = new Dictionary<string, (string Pelanggan, string CaraBayar)>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in await conn.QueryAsync<dynamic>("""
            SELECT TRIM(NOTRANS) AS NOTRANS,
                   TRIM(NAMA_PELANGGAN) AS PELANGGAN,
                   TRIM(COALESCE(CARA_BAYAR, 'Tunai')) AS CARA_BAYAR
            FROM TRANS_JUAL
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            """, new { From = dFrom, ToNext = dToNext }))
        {
            string no = Convert.ToString(h.NOTRANS)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(no)) continue;
            string pel = Convert.ToString(h.PELANGGAN)?.Trim() ?? string.Empty;
            string bayar = Convert.ToString(h.CARA_BAYAR)?.Trim() ?? "Tunai";
            headerMap[no] = (string.IsNullOrWhiteSpace(pel) ? "Tunai" : pel, string.IsNullOrWhiteSpace(bayar) ? "Tunai" : bayar);
        }

        var details = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(NOTRANS) AS NOTRANS,
                   TRIM(KODE_BARANG) AS KODE_BARANG,
                   TGL_JUAL,
                   COALESCE(TJUAL, 1) AS TJUAL,
                   COALESCE(QTY, 0) AS QTY,
                   COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                   COALESCE(DISKON, 0) AS DISKON
            FROM TRANS_JUAL_DETIL
            WHERE TGL_JUAL >= @From AND TGL_JUAL < @ToNext
            ORDER BY TGL_JUAL DESC, NOTRANS DESC
            """, new { From = dFrom, ToNext = dToNext });

        var items = new List<SalesItemDto>();
        var distinctInvoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        decimal totalDiskon = 0m;
        decimal totalBersih = 0m;

        foreach (var r in details)
        {
            string noInv = Convert.ToString(r.NOTRANS)?.Trim() ?? string.Empty;
            string kode = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            bool hasItem = itemMap.TryGetValue(kode, out var bm);

            if (divFilter is not null)
            {
                if (!hasItem || !string.Equals(bm.DivKode, divFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            if (kelFilter is not null)
            {
                var itemKel = hasItem ? bm.KelKode : string.Empty;
                bool match = kelFilter == "-"
                    ? string.IsNullOrEmpty(itemKel)
                    : string.Equals(itemKel, kelFilter, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
            }

            var hdr = headerMap.TryGetValue(noInv, out var hInfo) ? hInfo : ("Tunai", "Tunai");
            string pelanggan = hdr.Item1;
            string caraBayar = hdr.Item2;
            string namaBarang = hasItem ? bm.Nama : kode;
            string satuan = hasItem ? bm.Satuan : "PCS";

            if (qFilter is not null)
            {
                bool hit = noInv.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || pelanggan.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || kode.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || namaBarang.Contains(qFilter, StringComparison.OrdinalIgnoreCase)
                    || (hasItem && !string.IsNullOrEmpty(bm.Barcode) && bm.Barcode.Contains(qFilter, StringComparison.OrdinalIgnoreCase))
                    || (hasItem && !string.IsNullOrEmpty(bm.Barcode2) && bm.Barcode2.Contains(qFilter, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
            }

            int sign = Convert.ToInt32(r.TJUAL) == 1 ? 1 : -1;
            decimal qty = sign * Convert.ToDecimal(r.QTY);
            decimal harga = Convert.ToDecimal(r.HRG_JUAL);
            decimal diskon = sign * Convert.ToDecimal(r.DISKON);
            decimal subtotal = (qty * harga) - diskon;

            string kategori = hasItem && !string.IsNullOrEmpty(bm.KelKode) && kelMap.TryGetValue(bm.KelKode, out var kn)
                ? kn
                : "Tanpa Kelompok";

            if (!string.IsNullOrEmpty(noInv)) distinctInvoices.Add(noInv);
            totalDiskon += diskon;
            totalBersih += subtotal;

            items.Add(new SalesItemDto(
                Tanggal: Convert.ToDateTime(r.TGL_JUAL).Date,
                NoInvoice: noInv,
                NamaPelanggan: pelanggan,
                Kategori: kategori,
                Qty: qty,
                HargaSatuan: harga,
                Diskon: diskon,
                Subtotal: subtotal,
                KodeBarang: kode,
                NamaBarang: namaBarang,
                Satuan: satuan,
                CaraBayar: caraBayar));
        }

        int totalTx = distinctInvoices.Count;
        decimal avgTx = totalTx > 0 ? Math.Round(totalBersih / totalTx, 0) : 0m;

        var scopeParts = new List<string>
        {
            divFilter is null ? "Semua Divisi" : (divMap.TryGetValue(divFilter, out var dn) ? dn : divFilter)
        };
        if (kelFilter is not null)
            scopeParts.Add(kelFilter == "-" ? "Tanpa Kelompok" : (kelMap.TryGetValue(kelFilter, out var kln) ? kln : kelFilter));
        if (qFilter is not null)
            scopeParts.Add($"Cari: \"{qFilter}\"");

        var dto = new SalesReportDto(
            Company: company,
            JudulLaporan: "Laporan Rincian Penjualan",
            StartDate: dFrom,
            EndDate: dTo,
            ScopeLabel: string.Join(" · ", scopeParts),
            DicetakOleh: printedBy,
            WaktuCetak: DateTime.Now,
            TotalTransaksi: totalTx,
            TotalDiskon: totalDiskon,
            TotalPenjualanBersih: totalBersih,
            RataRataTransaksi: avgTx,
            Items: items);

        var bytes = new SalesReportDocument(dto).GeneratePdf();
        var fileName = $"rincian_penjualan_{dFrom:yyyyMMdd}_{dTo:yyyyMMdd}.pdf";
        return (bytes, fileName);
    }

    public async Task<(byte[] Bytes, string FileName)> BuildPurchasingDetailPdfAsync(
        DateTime? from,
        DateTime? to,
        string? subMode,
        string? q,
        string printedBy)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var dTo = (to ?? DateTime.Today).Date;
        var dFrom = (from ?? dTo.AddDays(-29)).Date;
        if (dTo < dFrom) (dFrom, dTo) = (dTo, dFrom);
        var dToNext = dTo.AddDays(1);
        var qFilter = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        bool wantReturns = string.Equals(subMode, "returns", StringComparison.OrdinalIgnoreCase);

        var company = await LoadCompanyProfileAsync(conn);

        var itemMap = new Dictionary<string, (string Nama, string Satuan, string KelKode)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_BARANG) AS KODE, TRIM(NAMA_BARANG) AS NAMA, TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN, TRIM(KELOMPOK) AS KELOMPOK FROM BARANG"))
        {
            string k = Convert.ToString(b.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k))
                itemMap[k] = (Convert.ToString(b.NAMA)?.Trim() ?? k, Convert.ToString(b.SATUAN)?.Trim() ?? "PCS", Convert.ToString(b.KELOMPOK)?.Trim() ?? string.Empty);
        }

        var kelMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_KELOMPOK) AS KODE, TRIM(NAMA_KELOMPOK) AS NAMA FROM KELOMPOK"))
        {
            string k = Convert.ToString(g.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) kelMap[k] = Convert.ToString(g.NAMA)?.Trim() ?? k;
        }

        var supMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_PEMASOK) AS KODE, TRIM(NAMA_PEMASOK) AS NAMA FROM PEMASOK"))
        {
            string k = Convert.ToString(s.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(k)) supMap[k] = Convert.ToString(s.NAMA)?.Trim() ?? k;
        }

        var headers = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(NOTRANS) AS NOTRANS,
                   TRIM(COALESCE(NOREF, '')) AS NOREF,
                   TRIM(COALESCE(KODE, '')) AS KODE_TRX,
                   TGL_TRANS,
                   TRIM(COALESCE(KODE_PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   TRIM(COALESCE(CARA_BAYAR, 'Tunai')) AS CARA_BAYAR
            FROM TRANS_BELI
            WHERE TGL_TRANS >= @From AND TGL_TRANS < @ToNext
            ORDER BY TGL_TRANS DESC, NOTRANS DESC
            """, new { From = dFrom, ToNext = dToNext })).ToList();

        var items = new List<SalesItemDto>();
        var distinctTx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        decimal totalDiskon = 0m, totalNet = 0m;

        foreach (var h in headers)
        {
            string nt = Convert.ToString(h.NOTRANS)?.Trim() ?? string.Empty;
            string noref = Convert.ToString(h.NOREF)?.Trim() ?? string.Empty;
            string kt = Convert.ToString(h.KODE_TRX)?.Trim().ToUpperInvariant() ?? string.Empty;
            bool isRet = kt == "PR" || nt.StartsWith("PR", StringComparison.OrdinalIgnoreCase) || nt.StartsWith("RB", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(noref);
            if (wantReturns != isRet) continue;

            string kdSup = Convert.ToString(h.KODE_PEMASOK)?.Trim() ?? string.Empty;
            string nmSup = Convert.ToString(h.NAMA_PEMASOK)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(nmSup) && !string.IsNullOrEmpty(kdSup) && supMap.TryGetValue(kdSup, out var mappedSup))
                nmSup = mappedSup;
            if (string.IsNullOrEmpty(nmSup)) nmSup = string.IsNullOrEmpty(kdSup) ? "Pemasok Umum" : kdSup;
            string pay = Convert.ToString(h.CARA_BAYAR)?.Trim() ?? "Tunai";
            DateTime tgl = h.TGL_TRANS is DateTime dtv ? dtv.Date : dFrom;

            var detRows = await conn.QueryAsync<dynamic>("SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = nt });
            foreach (var raw in detRows)
            {
                var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in (IDictionary<string, object?>)raw) d[kv.Key] = kv.Value;

                string GetS(string k, string fb = "") => d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? (Convert.ToString(v)?.Trim() ?? fb) : fb;
                decimal GetD(string k) => d.TryGetValue(k, out var v) && v is not null && v is not DBNull ? Convert.ToDecimal(v) : 0m;

                string kode = GetS("KODE_BARANG");
                bool hasItem = itemMap.TryGetValue(kode, out var bm);
                string nama = GetS("NAMA_BARANG");
                if (string.IsNullOrEmpty(nama)) nama = hasItem ? bm.Nama : kode;
                string sat = GetS("SATUAN");
                if (string.IsNullOrEmpty(sat)) sat = hasItem ? bm.Satuan : "PCS";
                string kategori = hasItem && !string.IsNullOrEmpty(bm.KelKode) && kelMap.TryGetValue(bm.KelKode, out var kn) ? kn : "Umum";

                if (qFilter is not null &&
                    !nt.Contains(qFilter, StringComparison.OrdinalIgnoreCase) &&
                    !nmSup.Contains(qFilter, StringComparison.OrdinalIgnoreCase) &&
                    !kode.Contains(qFilter, StringComparison.OrdinalIgnoreCase) &&
                    !nama.Contains(qFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                decimal qty = GetD("QTY");
                decimal hrg = GetD("HRG_BELI");
                decimal disc = GetD("DISKON");
                if (disc == 0m) disc = GetD("POTONGAN");
                decimal sub = GetD("SUBTOTAL");
                if (sub == 0m) sub = (qty * hrg) - disc;
                if (isRet) { qty = -Math.Abs(qty); sub = -Math.Abs(sub); }

                distinctTx.Add(nt);
                totalDiskon += disc;
                totalNet += sub;

                items.Add(new SalesItemDto(
                    Tanggal: tgl,
                    NoInvoice: nt,
                    NamaPelanggan: nmSup,
                    Kategori: kategori,
                    Qty: qty,
                    HargaSatuan: hrg,
                    Diskon: disc,
                    Subtotal: sub,
                    KodeBarang: kode,
                    NamaBarang: nama,
                    Satuan: sat,
                    CaraBayar: pay));
            }
        }

        int totalTx = distinctTx.Count;
        decimal avgTx = totalTx > 0 ? Math.Round(totalNet / totalTx, 0) : 0m;
        var title = wantReturns ? "Laporan Retur Pembelian" : "Laporan Rincian Pembelian";

        var dto = new SalesReportDto(
            Company: company,
            JudulLaporan: title,
            StartDate: dFrom,
            EndDate: dTo,
            ScopeLabel: qFilter is null ? "Semua Pemasok" : $"Cari: \"{qFilter}\"",
            DicetakOleh: printedBy,
            WaktuCetak: DateTime.Now,
            TotalTransaksi: totalTx,
            TotalDiskon: totalDiskon,
            TotalPenjualanBersih: totalNet,
            RataRataTransaksi: avgTx,
            Items: items);

        var bytes = new SalesReportDocument(dto).GeneratePdf();
        var fileName = $"{(wantReturns ? "retur_pembelian" : "rincian_pembelian")}_{dFrom:yyyyMMdd}_{dTo:yyyyMMdd}.pdf";
        return (bytes, fileName);
    }

    public async Task<(byte[] Bytes, string FileName)> BuildGenericReportPdfAsync(
        string reportKey,
        ReportDataset dataset,
        IReadOnlyList<Dictionary<string, object?>> orderedRows,
        string printedBy)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var company = await LoadCompanyProfileAsync(conn);

        var (columns, rows, grandTotal) = MapTable(reportKey, orderedRows);
        var meta = dataset.Meta;

        var kpis = new List<ReportPdfKpiDto>();
        if (!string.IsNullOrWhiteSpace(meta.Kpi1Title))
            kpis.Add(new(meta.Kpi1Title, meta.Kpi1Value, meta.Kpi1Sub));
        if (!string.IsNullOrWhiteSpace(meta.Kpi2Title))
            kpis.Add(new(meta.Kpi2Title, meta.Kpi2Value, meta.Kpi2Sub));
        if (!string.IsNullOrWhiteSpace(meta.Kpi3Title))
            kpis.Add(new(meta.Kpi3Title, meta.Kpi3Value, meta.Kpi3Sub));
        if (!string.IsNullOrWhiteSpace(meta.Kpi4Title))
            kpis.Add(new(meta.Kpi4Title, meta.Kpi4Value, meta.Kpi4Sub));

        var dto = new ReportPdfTableDto(
            Company: company,
            JudulLaporan: string.IsNullOrWhiteSpace(meta.ReportTitle) ? reportKey : meta.ReportTitle,
            PeriodeLabel: string.IsNullOrWhiteSpace(meta.Subtitle) ? $"Dicetak {PdfDocumentStyles.FormatDateLong(DateTime.Today)}" : meta.Subtitle,
            ScopeLabel: $"{PdfDocumentStyles.FormatInt(orderedRows.Count)} baris data · A4 Portrait",
            DicetakOleh: printedBy,
            WaktuCetak: DateTime.Now,
            Kpis: kpis,
            Columns: columns,
            Rows: rows,
            GrandTotalRow: grandTotal,
            Footnote: meta.Footnote);

        var bytes = new GenericReportPdfDocument(dto).GeneratePdf();
        var safeSlug = reportKey.Replace('-', '_');
        return (bytes, $"{safeSlug}_{DateTime.Now:yyyyMMdd}.pdf");
    }

    private Task<CompanyProfileDto> LoadCompanyProfileAsync(FbConnection conn) =>
        _profiles.LoadCompanyProfileAsync(conn);

    private static decimal Dec(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is not null ? Convert.ToDecimal(v) : 0m;

    private static int Int(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is not null ? Convert.ToInt32(v) : 0;

    private static string Str(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is not null ? Convert.ToString(v)?.Trim() ?? string.Empty : string.Empty;

    private static string Pct(decimal v) => $"{v.ToString("N1", PdfDocumentStyles.IdCulture)}%";

    private static (List<ReportPdfColumnDto> Cols, List<IReadOnlyList<string>> Rows, IReadOnlyList<string>? Total) MapTable(
        string reportKey,
        IReadOnlyList<Dictionary<string, object?>> src)
    {
        var Rp = PdfDocumentStyles.FormatRupiah;
        var Qty = PdfDocumentStyles.FormatQty;
        var Num = PdfDocumentStyles.FormatInt;

        switch (reportKey)
        {
            case "profit-loss":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Tanggal", 66, PdfCellAlign.Center, true),
                    new("Transaksi", 56, PdfCellAlign.Center, true),
                    new("Margin", 48, PdfCellAlign.Right, true),
                    new("Omzet Bersih", 1.1f, PdfCellAlign.Right),
                    new("HPP Bersih", 1.0f, PdfCellAlign.Right),
                    new("Laba Kotor", 1.0f, PdfCellAlign.Right)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "TGL_TRANS"),
                    Int(r, "JML_RETUR") > 0 ? $"{Num(Int(r, "JML_TRANSAKSI"))} / {Num(Int(r, "JML_RETUR"))}r" : Num(Int(r, "JML_TRANSAKSI")),
                    Pct(Dec(r, "MARGIN_PERSEN")),
                    Rp(Dec(r, "OMZET_BERSIH")),
                    Rp(Dec(r, "TOTAL_HPP")),
                    Rp(Dec(r, "LABA_KOTOR"))
                ]).ToList();
                var totTx = src.Sum(r => Int(r, "JML_TRANSAKSI"));
                var totOmz = src.Sum(r => Dec(r, "OMZET_BERSIH"));
                var totHpp = src.Sum(r => Dec(r, "TOTAL_HPP"));
                var totLaba = totOmz - totHpp;
                var total = new[] { "GRAND TOTAL", Num(totTx), totOmz > 0 ? Pct(totLaba / totOmz * 100m) : "0,0%", Rp(totOmz), Rp(totHpp), Rp(totLaba) };
                return (cols, rows, total);
            }

            case "posisi-stok":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 68, PdfCellAlign.Center, true),
                    new("Nama Barang", 2.1f, PdfCellAlign.Left),
                    new("Hrg Beli", 64, PdfCellAlign.Right, true),
                    new("Stok", 56, PdfCellAlign.Right, true),
                    new("Harga Jual", 64, PdfCellAlign.Right, true),
                    new("Status", 50, PdfCellAlign.Center, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Rp(Dec(r, "HRG_BELI")),
                    $"{Qty(Dec(r, "STOK_AKHIR"))} {Str(r, "SATUAN")}".Trim(),
                    Rp(Dec(r, "HRG_JUAL")),
                    Str(r, "STATUS_STOK")
                ]).ToList();
                var totStok = src.Where(r => Dec(r, "STOK_AKHIR") > 0).Sum(r => Dec(r, "STOK_AKHIR"));
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "-", $"{Qty(totStok)} (>0)", "-", "-"]);
            }

            case "sales-by-hour":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Jam", 46, PdfCellAlign.Center, true),
                    new("Segmen", 1.1f, PdfCellAlign.Left),
                    new("Transaksi", 54, PdfCellAlign.Right, true),
                    new("Total Omzet", 1.2f, PdfCellAlign.Right),
                    new("Rata Struk", 1.0f, PdfCellAlign.Right),
                    new("Porsi", 48, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "JAM"),
                    Str(r, "SEGMEN"),
                    Num(Int(r, "JML_TRANSAKSI")),
                    Rp(Dec(r, "TOTAL_OMZET")),
                    Rp(Dec(r, "RATA_STRUK")),
                    Pct(Dec(r, "PORSI_PERSEN"))
                ]).ToList();
                var totTx = src.Sum(r => Int(r, "JML_TRANSAKSI"));
                var totOmz = src.Sum(r => Dec(r, "TOTAL_OMZET"));
                return (cols, rows, ["TOTAL", "-", Num(totTx), Rp(totOmz), Rp(totTx > 0 ? totOmz / totTx : 0m), "100,0%"]);
            }

            case "sales-by-division":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Kode", 50, PdfCellAlign.Center, true),
                    new("Nama Divisi", 1.6f, PdfCellAlign.Left),
                    new("Transaksi", 56, PdfCellAlign.Right, true),
                    new("Omzet Bersih", 1.1f, PdfCellAlign.Right),
                    new("Laba Kotor", 1.0f, PdfCellAlign.Right),
                    new("Porsi", 48, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_DIVISI"),
                    Str(r, "NAMA_DIVISI"),
                    Num(Int(r, "JML_TRANSAKSI")),
                    Rp(Dec(r, "TOTAL")),
                    Rp(Dec(r, "LABA_KOTOR")),
                    Pct(Dec(r, "PORSI_PERSEN"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} divisi", Num(src.Sum(r => Int(r, "JML_TRANSAKSI"))), Rp(src.Sum(r => Dec(r, "TOTAL"))), Rp(src.Sum(r => Dec(r, "LABA_KOTOR"))), "100,0%"]);
            }

            case "sales-by-payment":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Cara Bayar", 1.6f, PdfCellAlign.Left),
                    new("Kategori", 62, PdfCellAlign.Center, true),
                    new("Transaksi", 56, PdfCellAlign.Right, true),
                    new("Porsi", 48, PdfCellAlign.Right, true),
                    new("Total Nilai", 1.1f, PdfCellAlign.Right),
                    new("Rata Nilai", 1.0f, PdfCellAlign.Right)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "CARA_BAYAR"),
                    Str(r, "KATEGORI"),
                    Num(Int(r, "JML_TRANSAKSI")),
                    Pct(Dec(r, "PORSI_PERSEN")),
                    Rp(Dec(r, "TOTAL")),
                    Rp(Dec(r, "RATA_NILAI"))
                ]).ToList();
                var totTx = src.Sum(r => Int(r, "JML_TRANSAKSI"));
                var tot = src.Sum(r => Dec(r, "TOTAL"));
                return (cols, rows, ["TOTAL", "-", Num(totTx), "100,0%", Rp(tot), Rp(totTx > 0 ? tot / totTx : 0m)]);
            }

            case "sales-by-card":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Bank / Kanal", 1.3f, PdfCellAlign.Left),
                    new("Jenis", 46, PdfCellAlign.Center, true),
                    new("Trx", 34, PdfCellAlign.Right, true),
                    new("Pokok", 68, PdfCellAlign.Right, true),
                    new("Admin", 56, PdfCellAlign.Right, true),
                    new("Bruto", 70, PdfCellAlign.Right, true),
                    new("Est. Bank", 70, PdfCellAlign.Right, true),
                    new("Porsi", 42, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "NAMA_BANK"),
                    Str(r, "JENIS_KARTU"),
                    Num(Int(r, "JML_TRANSAKSI")),
                    Rp(Dec(r, "POKOK_BELANJA")),
                    Rp(Dec(r, "BIAYA_ADMIN")),
                    Rp(Dec(r, "TOTAL_NILAI")),
                    Rp(Dec(r, "EST_MASUK_BANK")),
                    Pct(Dec(r, "PORSI_PERSEN"))
                ]).ToList();
                return (cols, rows,
                [
                    "TOTAL",
                    "-",
                    Num(src.Sum(r => Int(r, "JML_TRANSAKSI"))),
                    Rp(src.Sum(r => Dec(r, "POKOK_BELANJA"))),
                    Rp(src.Sum(r => Dec(r, "BIAYA_ADMIN"))),
                    Rp(src.Sum(r => Dec(r, "TOTAL_NILAI"))),
                    Rp(src.Sum(r => Dec(r, "EST_MASUK_BANK"))),
                    "100,0%"
                ]);
            }

            case "sales-by-product":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 58, PdfCellAlign.Center, true),
                    new("Nama Produk", 1.8f, PdfCellAlign.Left),
                    new("Hrg Beli", 54, PdfCellAlign.Right, true),
                    new("Hrg Jual", 54, PdfCellAlign.Right, true),
                    new("Qty", 42, PdfCellAlign.Right, true),
                    new("Omzet Bersih", 62, PdfCellAlign.Right, true),
                    new("Laba (%)", 72, PdfCellAlign.Right, true),
                    new("Status", 38, PdfCellAlign.Center, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Rp(Dec(r, "HRG_BELI")),
                    Rp(Dec(r, "HRG_JUAL")),
                    Qty(Dec(r, "QTY_BERSIH")),
                    Rp(Dec(r, "OMZET_BERSIH")),
                    $"{Rp(Dec(r, "LABA_KOTOR"))} ({Pct(Dec(r, "MARGIN_PERSEN"))})",
                    Str(r, "STATUS")
                ]).ToList();
                var totOmz = src.Sum(r => Dec(r, "OMZET_BERSIH"));
                var totLaba = src.Sum(r => Dec(r, "LABA_KOTOR"));
                var totMargin = totOmz > 0 ? totLaba / totOmz * 100m : 0m;
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "-", "-", Qty(src.Sum(r => Dec(r, "QTY_BERSIH"))), Rp(totOmz), $"{Rp(totLaba)} ({Pct(totMargin)})", "-"]);
            }

            case "top-items":
            case "top-revenue":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("# / SKU", 76, PdfCellAlign.Center, true),
                    new("Nama Barang", 2.0f, PdfCellAlign.Left),
                    new("Margin", 46, PdfCellAlign.Right, true),
                    new("Qty", 54, PdfCellAlign.Right, true),
                    new("Omzet Bersih", 74, PdfCellAlign.Right, true),
                    new("Laba Kotor", 72, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    $"#{Int(r, "PERINGKAT")} · {Str(r, "KODE_BARANG")}",
                    Str(r, "NAMA_BARANG"),
                    Pct(Dec(r, "MARGIN_PERSEN")),
                    Qty(Dec(r, "QTY_TERJUAL")),
                    Rp(Dec(r, "TOTAL_OMZET")),
                    Rp(Dec(r, "LABA_KOTOR"))
                ]).ToList();
                var totOmz = src.Sum(r => Dec(r, "TOTAL_OMZET"));
                var totLaba = src.Sum(r => Dec(r, "LABA_KOTOR"));
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", totOmz > 0 ? Pct(totLaba / totOmz * 100m) : "0,0%", Qty(src.Sum(r => Dec(r, "QTY_TERJUAL"))), Rp(totOmz), Rp(totLaba)]);
            }

            case "low-stock":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 62, PdfCellAlign.Center, true),
                    new("Nama Barang", 1.8f, PdfCellAlign.Left),
                    new("Pemasok", 1.0f, PdfCellAlign.Left),
                    new("Stok/Min", 52, PdfCellAlign.Right, true),
                    new("Saran PO", 48, PdfCellAlign.Right, true),
                    new("Est. Modal", 68, PdfCellAlign.Right, true),
                    new("Status", 42, PdfCellAlign.Center, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Str(r, "NAMA_PEMASOK"),
                    $"{Qty(Dec(r, "STOK_AKHIR"))}/{Qty(Dec(r, "STOK_MIN"))}",
                    $"+{Qty(Dec(r, "REKOMENDASI_PO"))}",
                    Rp(Dec(r, "ESTIMASI_MODAL")),
                    Str(r, "STATUS")
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "-", "-", $"+{Qty(src.Sum(r => Dec(r, "REKOMENDASI_PO")))}", Rp(src.Sum(r => Dec(r, "ESTIMASI_MODAL"))), "-"]);
            }

            case "over-stock":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 66, PdfCellAlign.Center, true),
                    new("Nama Barang", 2.0f, PdfCellAlign.Left),
                    new("Sisa Hari", 54, PdfCellAlign.Center, true),
                    new("Stok/Maks", 58, PdfCellAlign.Right, true),
                    new("Lebih", 46, PdfCellAlign.Right, true),
                    new("Nilai Over", 74, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Str(r, "EST_SISA_HARI"),
                    $"{Qty(Dec(r, "STOK_AKHIR"))}/{Qty(Dec(r, "STOK_MAKS"))}",
                    $"+{Qty(Dec(r, "KELEBIHAN_QTY"))}",
                    Rp(Dec(r, "NILAI_OVER_STOK"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "-", "-", $"+{Qty(src.Sum(r => Dec(r, "KELEBIHAN_QTY")))}", Rp(src.Sum(r => Dec(r, "NILAI_OVER_STOK")))]);
            }

            case "zero-stock":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 68, PdfCellAlign.Center, true),
                    new("Nama Barang", 2.0f, PdfCellAlign.Left),
                    new("Pemasok", 1.1f, PdfCellAlign.Left),
                    new("Terakhir Jual", 66, PdfCellAlign.Center, true),
                    new("Stok", 46, PdfCellAlign.Right, true),
                    new("Status", 46, PdfCellAlign.Center, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Str(r, "NAMA_PEMASOK"),
                    Str(r, "TGL_JUAL_AKHIR"),
                    Qty(Dec(r, "STOK_AKHIR")),
                    Str(r, "STATUS")
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU kosong", "-", "-", "-", "-"]);
            }

            case "dead-stock":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 66, PdfCellAlign.Center, true),
                    new("Nama Barang", 2.0f, PdfCellAlign.Left),
                    new("Hrg Beli", 62, PdfCellAlign.Right, true),
                    new("Terakhir Jual", 82, PdfCellAlign.Center, true),
                    new("Stok", 44, PdfCellAlign.Right, true),
                    new("Modal Mengendap", 76, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Rp(Dec(r, "HRG_BELI")),
                    $"{Str(r, "TGL_JUAL_AKHIR")} ({Str(r, "HARI_TIDAK_TERJUAL")})",
                    Qty(Dec(r, "STOK_AKHIR")),
                    Rp(Dec(r, "NILAI_MENGENDAP"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "-", "-", Qty(src.Sum(r => Dec(r, "STOK_AKHIR"))), Rp(src.Sum(r => Dec(r, "NILAI_MENGENDAP")))]);
            }

            case "stock-valuation":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 66, PdfCellAlign.Center, true),
                    new("Nama Barang", 2.0f, PdfCellAlign.Left),
                    new("Porsi", 46, PdfCellAlign.Right, true),
                    new("Stok", 56, PdfCellAlign.Right, true),
                    new("Harga Beli", 66, PdfCellAlign.Right, true),
                    new("Nilai Modal", 78, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Pct(Dec(r, "PORSI_PERSEN")),
                    $"{Qty(Dec(r, "STOK_AKHIR"))} {Str(r, "SATUAN")}".Trim(),
                    Rp(Dec(r, "HRG_BELI")),
                    Rp(Dec(r, "NILAI_PERSEDIAAN"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "100,0%", Qty(src.Sum(r => Dec(r, "STOK_AKHIR"))), "-", Rp(src.Sum(r => Dec(r, "NILAI_PERSEDIAAN")))]);
            }

            case "sales-by-group":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Kode", 56, PdfCellAlign.Center, true),
                    new("Nama Kelompok", 1.8f, PdfCellAlign.Left),
                    new("Qty", 50, PdfCellAlign.Right, true),
                    new("Omzet Bersih", 1.0f, PdfCellAlign.Right),
                    new("Laba Kotor", 1.0f, PdfCellAlign.Right),
                    new("Kontribusi", 52, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_KELOMPOK"),
                    Str(r, "NAMA_KELOMPOK"),
                    Qty(Dec(r, "QTY_TERJUAL")),
                    Rp(Dec(r, "OMZET_BERSIH")),
                    Rp(Dec(r, "LABA_KOTOR")),
                    Pct(Dec(r, "KONTRIBUSI"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} Kelompok", Qty(src.Sum(r => Dec(r, "QTY_TERJUAL"))), Rp(src.Sum(r => Dec(r, "OMZET_BERSIH"))), Rp(src.Sum(r => Dec(r, "LABA_KOTOR"))), "100,0%"]);
            }

            case "salesman-commission":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Kode", 64, PdfCellAlign.Center, true),
                    new("Nama Karyawan", 1.8f, PdfCellAlign.Left),
                    new("Jml Transaksi", 70, PdfCellAlign.Right, true),
                    new("Total Komisi", 1.0f, PdfCellAlign.Right),
                    new("Porsi", 52, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_KARYAWAN"),
                    Str(r, "NAMA_KARYAWAN"),
                    Num(Int(r, "JML_KOMISI")),
                    Rp(Dec(r, "TOTAL_KOMISI")),
                    Pct(Dec(r, "PORSI"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} Salesman", Num(src.Sum(r => Int(r, "JML_KOMISI"))), Rp(src.Sum(r => Dec(r, "TOTAL_KOMISI"))), "100,0%"]);
            }

            case "loyalty-redemptions":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Tanggal", 58, PdfCellAlign.Center, true),
                    new("Jenis", 60, PdfCellAlign.Center, true),
                    new("No. Transaksi", 76, PdfCellAlign.Left, true),
                    new("Pelanggan", 1.2f, PdfCellAlign.Left),
                    new("Keterangan", 1.2f, PdfCellAlign.Left),
                    new("Nilai / Poin", 76, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r =>
                {
                    var poin = Dec(r, "POIN");
                    var nilai = Dec(r, "NILAI");
                    var valText = poin > 0 && nilai > 0
                        ? $"{Rp(nilai)} ({Qty(poin)} pt)"
                        : poin > 0 ? $"{Qty(poin)} poin" : Rp(nilai);
                    return (IReadOnlyList<string>)
                    [
                        Str(r, "TGL"),
                        Str(r, "JENIS"),
                        Str(r, "NOTRANS"),
                        Str(r, "PELANGGAN"),
                        Str(r, "KETERANGAN"),
                        valText
                    ];
                }).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} entri", "-", "-", $"{Qty(src.Sum(r => Dec(r, "POIN")))} poin", Rp(src.Sum(r => Dec(r, "NILAI")))]);
            }

            case "item-history":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Tanggal", 54, PdfCellAlign.Center, true),
                    new("No. Transaksi", 72, PdfCellAlign.Left, true),
                    new("Barang", 1.4f, PdfCellAlign.Left),
                    new("Keterangan", 1.0f, PdfCellAlign.Left),
                    new("Masuk", 44, PdfCellAlign.Right, true),
                    new("Keluar", 44, PdfCellAlign.Right, true),
                    new("Saldo", 48, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "TGL_TRANS"),
                    Str(r, "NOTRANS"),
                    Str(r, "NAMA_BARANG"),
                    Str(r, "KETERANGAN"),
                    Qty(Dec(r, "MASUK")),
                    Qty(Dec(r, "KELUAR")),
                    Qty(Dec(r, "STOK_AKHIR"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} mutasi", "-", "-", Qty(src.Sum(r => Dec(r, "MASUK"))), Qty(src.Sum(r => Dec(r, "KELUAR"))), "-"]);
            }

            case "service-orders":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("Tgl Terima", 58, PdfCellAlign.Center, true),
                    new("No. Order", 74, PdfCellAlign.Left, true),
                    new("Pelanggan", 1.2f, PdfCellAlign.Left),
                    new("Perangkat / Keluhan", 1.4f, PdfCellAlign.Left),
                    new("Status", 58, PdfCellAlign.Center, true),
                    new("Total Biaya", 76, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "TGL_TERIMA"),
                    Str(r, "NOTRANS"),
                    Str(r, "PELANGGAN"),
                    Str(r, "PERANGKAT"),
                    Str(r, "STATUS"),
                    Rp(Dec(r, "TOTAL_BIAYA"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} order", "-", "-", "-", Rp(src.Sum(r => Dec(r, "TOTAL_BIAYA")))]);
            }

            case "expiring":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 64, PdfCellAlign.Center, true),
                    new("Nama Barang", 1.8f, PdfCellAlign.Left),
                    new("Tgl Expired", 60, PdfCellAlign.Center, true),
                    new("Sisa Hari", 54, PdfCellAlign.Right, true),
                    new("Stok", 46, PdfCellAlign.Right, true),
                    new("Nilai Risiko", 76, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Str(r, "TGL_EXP"),
                    Str(r, "SISA_HARI"),
                    Qty(Dec(r, "STOK_AKHIR")),
                    Rp(Dec(r, "NILAI_RISIKO"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "-", "-", Qty(src.Sum(r => Dec(r, "STOK_AKHIR"))), Rp(src.Sum(r => Dec(r, "NILAI_RISIKO")))]);
            }

            case "forecast":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 58, PdfCellAlign.Center, true),
                    new("Nama Barang", 1.6f, PdfCellAlign.Left),
                    new("Stok", 42, PdfCellAlign.Right, true),
                    new("Min", 38, PdfCellAlign.Right, true),
                    new("Avg/Hr", 42, PdfCellAlign.Right, true),
                    new("Habis", 46, PdfCellAlign.Right, true),
                    new("Saran Order", 56, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Qty(Dec(r, "STOK_AKHIR")),
                    Qty(Dec(r, "STOK_MIN")),
                    Qty(Dec(r, "AVG_DAILY_SALES")),
                    Str(r, "EST_HARI_HABIS"),
                    Qty(Dec(r, "SUGGESTED_ORDER_QTY"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", Qty(src.Sum(r => Dec(r, "STOK_AKHIR"))), "-", "-", "-", Qty(src.Sum(r => Dec(r, "SUGGESTED_ORDER_QTY")))]);
            }

            case "consignment-sales":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("SKU", 58, PdfCellAlign.Center, true),
                    new("Nama Barang", 1.5f, PdfCellAlign.Left),
                    new("Pemasok", 1.1f, PdfCellAlign.Left),
                    new("Sisa Stok", 46, PdfCellAlign.Right, true),
                    new("Terjual", 46, PdfCellAlign.Right, true),
                    new("Hak Pemasok", 78, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "KODE_BARANG"),
                    Str(r, "NAMA_BARANG"),
                    Str(r, "NAMA_PEMASOK"),
                    Qty(Dec(r, "STOK_AKHIR")),
                    Qty(Dec(r, "QTY_TERJUAL")),
                    Rp(Dec(r, "HAK_PEMASOK"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} SKU", "-", Qty(src.Sum(r => Dec(r, "STOK_AKHIR"))), Qty(src.Sum(r => Dec(r, "QTY_TERJUAL"))), Rp(src.Sum(r => Dec(r, "HAK_PEMASOK")))]);
            }

            case "purchasing-summary":
            {
                bool isBySup = src.Count > 0 && src[0].ContainsKey("TOTAL_BELANJA");
                if (isBySup)
                {
                    var cols = new List<ReportPdfColumnDto>
                    {
                        new("Pemasok", 1.8f, PdfCellAlign.Left),
                        new("Transaksi", 56, PdfCellAlign.Right, true),
                        new("Total Belanja", 1.1f, PdfCellAlign.Right),
                        new("Sisa Hutang", 1.0f, PdfCellAlign.Right),
                        new("Porsi", 48, PdfCellAlign.Right, true)
                    };
                    var rows = src.Select(r => (IReadOnlyList<string>)
                    [
                        Str(r, "NAMA_PEMASOK"),
                        Num(Int(r, "JML_TRANS")),
                        Rp(Dec(r, "TOTAL_BELANJA")),
                        Rp(Dec(r, "TOTAL_HUTANG")),
                        Pct(Dec(r, "PORSI_PERSEN"))
                    ]).ToList();
                    return (cols, rows, ["TOTAL", Num(src.Sum(r => Int(r, "JML_TRANS"))), Rp(src.Sum(r => Dec(r, "TOTAL_BELANJA"))), Rp(src.Sum(r => Dec(r, "TOTAL_HUTANG"))), "100,0%"]);
                }

                var txCols = new List<ReportPdfColumnDto>
                {
                    new("No. Trans", 78, PdfCellAlign.Center, true),
                    new("Tanggal", 58, PdfCellAlign.Center, true),
                    new("Pemasok", 1.5f, PdfCellAlign.Left),
                    new("Item", 36, PdfCellAlign.Right, true),
                    new("Total", 78, PdfCellAlign.Right, true),
                    new("Status", 48, PdfCellAlign.Center, true)
                };
                var txRows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "NOTRANS"),
                    Str(r, "TGL_TRANS"),
                    Str(r, "NAMA_PEMASOK"),
                    Num(Int(r, "JML_ITEM")),
                    Rp(Dec(r, "TOTAL_TRANS")),
                    Str(r, "STATUS")
                ]).ToList();
                return (txCols, txRows, ["TOTAL", $"{Num(src.Count)} trx", "-", Num(src.Sum(r => Int(r, "JML_ITEM"))), Rp(src.Sum(r => Dec(r, "TOTAL_TRANS"))), "-"]);
            }

            case "sales-detail":
            {
                var cols = new List<ReportPdfColumnDto>
                {
                    new("No. Trans", 78, PdfCellAlign.Center, true),
                    new("Tanggal", 70, PdfCellAlign.Center, true),
                    new("Pelanggan", 1.3f, PdfCellAlign.Left),
                    new("Bayar", 52, PdfCellAlign.Center, true),
                    new("Item", 34, PdfCellAlign.Right, true),
                    new("Total", 76, PdfCellAlign.Right, true)
                };
                var rows = src.Select(r => (IReadOnlyList<string>)
                [
                    Str(r, "NOTRANS"),
                    Str(r, "TGL_TRANS"),
                    Str(r, "NAMA_PELANGGAN"),
                    Str(r, "CARA_BAYAR"),
                    Num(Int(r, "JML_ITEM")),
                    Rp(Dec(r, "TOTAL_TRANS"))
                ]).ToList();
                return (cols, rows, ["TOTAL", $"{Num(src.Count)} trx", "-", "-", Num(src.Sum(r => Int(r, "JML_ITEM"))), Rp(src.Sum(r => Dec(r, "TOTAL_TRANS")))]);
            }

            default:
                return ([new("Keterangan", 1, PdfCellAlign.Left)], [], null);
        }
    }
}


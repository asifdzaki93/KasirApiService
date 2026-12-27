using System.Globalization;
using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api")]
[Authorize]
public sealed class PurchasingInventoryController : ControllerBase
{
    private readonly InventoryPurchasingService _svc;
    private readonly IFirebirdDbFactory _db;

    public PurchasingInventoryController(InventoryPurchasingService svc, IFirebirdDbFactory db)
    {
        _svc = svc;
        _db = db;
    }

    // ==================== PEMBELIAN, PO, HUTANG, GIRO, RETUR ====================
    [HttpPost("purchasing/receipts")]
    [RequireMenu("MN0027")]
    public async Task<IActionResult> CreatePurchase([FromBody] CreatePurchaseRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreatePurchaseAsync(req, kdKar, nmKar)));
    }

    [HttpPost("purchasing/orders")]
    [RequireMenu("MN0026")]
    public async Task<IActionResult> CreatePurchaseOrder([FromBody] CreatePurchaseRequest req)
    {
        req.IsOrderOnly = true;
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreatePurchaseAsync(req, kdKar, nmKar)));
    }

    [HttpPost("purchasing/orders/{notrans}/receive")]
    [RequireMenu("MN0027")]
    public async Task<IActionResult> ReceiveOrder(
        string notrans,
        [FromQuery] string? kodeGudang = null,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ReceiveOrderRequest? req = null)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
            return Ok(ApiResponse<object>.Ok(await _svc.ReceiveOrderAsync(notrans, kodeGudang, kdKar, nmKar, req)));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpGet("purchasing/last-prices")]
    [ProducesResponseType(typeof(ApiResponse<List<LastPurchasePriceDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetLastPurchasePrices(
        [FromQuery] string? codes = null,
        [FromQuery] string? supplier = null,
        [FromQuery] int limit = 2000)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 5000);

        var codeList = string.IsNullOrWhiteSpace(codes)
            ? new List<string>()
            : codes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Distinct(StringComparer.OrdinalIgnoreCase)
                   .Take(500)
                   .ToList();

        var sup = string.IsNullOrWhiteSpace(supplier) ? null : supplier.Trim().ToUpperInvariant();

        var masterPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_BARANG) AS KD, COALESCE(HRG_BELI, 0) AS HB FROM BARANG"))
        {
            string kd = Convert.ToString(b.KD)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(kd)) masterPrices[kd] = Convert.ToDecimal(b.HB);
        }

        var supClause = sup is null ? "" : " AND UPPER(TRIM(COALESCE(b.KODE_PEMASOK, ''))) = @Sup";
        var histRows = await conn.QueryAsync<dynamic>($"""
            SELECT FIRST 25000
                TRIM(d.KODE_BARANG) AS KODE_BARANG,
                COALESCE(d.HRG_BELI, 0) AS HRG_BELI,
                b.TGL_TRANS,
                TRIM(b.NOTRANS) AS NOTRANS,
                TRIM(b.KODE_PEMASOK) AS KODE_PEMASOK,
                TRIM(b.NAMA_PEMASOK) AS NAMA_PEMASOK
            FROM TRANS_BELI_DETIL d
            JOIN TRANS_BELI b ON b.NOTRANS = d.NOTRANS
            WHERE COALESCE(b.STATUS_BELI, 0) = 1 AND COALESCE(d.HRG_BELI, 0) > 0{supClause}
            ORDER BY b.TGL_TRANS DESC, b.TID DESC
            """, new { Sup = sup });

        var latest = new Dictionary<string, LastPurchasePriceDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in histRows)
        {
            string kd = Convert.ToString(r.KODE_BARANG)?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(kd) || latest.ContainsKey(kd)) continue;
            decimal hrg = Convert.ToDecimal(r.HRG_BELI);
            string? tgl = r.TGL_TRANS is null or DBNull ? null : Convert.ToDateTime(r.TGL_TRANS).ToString("yyyy-MM-dd");
            masterPrices.TryGetValue(kd, out decimal masterHb);
            latest[kd] = new LastPurchasePriceDto(
                KodeBarang: kd,
                LastPurchasePrice: hrg,
                LastPurchaseDate: tgl,
                LastNotrans: Convert.ToString(r.NOTRANS)?.Trim(),
                KodePemasok: Convert.ToString(r.KODE_PEMASOK)?.Trim(),
                NamaPemasok: Convert.ToString(r.NAMA_PEMASOK)?.Trim(),
                MasterHrgBeli: masterHb);
            if (codeList.Count == 0 && latest.Count >= limit) break;
        }

        List<LastPurchasePriceDto> result;
        if (codeList.Count > 0)
        {
            result = codeList.Select(kd =>
            {
                if (latest.TryGetValue(kd, out var hit)) return hit;
                masterPrices.TryGetValue(kd, out decimal masterHb);
                return new LastPurchasePriceDto(kd, masterHb, null, null, null, null, masterHb);
            }).ToList();
        }
        else
        {
            result = latest.Values.Take(limit).ToList();
        }

        return Ok(ApiResponse<List<LastPurchasePriceDto>>.Ok(result, new { Total = result.Count }));
    }

    [HttpGet("purchasing/receipts")]
    [RequireMenu("MN0057")]
    public async Task<IActionResult> GetPurchases(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? q = null,
        [FromQuery] string? status = null,
        [FromQuery] string? supplier = null,
        [FromQuery] string? payment = null,
        [FromQuery] string? paymentStatus = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 25,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 200);
        page = Math.Max(1, page);
        int skip = (page - 1) * limit;

        var dFrom = (from ?? DateTime.Today.AddYears(-2)).Date;
        var dTo = (to ?? DateTime.Today).Date;
        var qTrim = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant();
        var st = string.IsNullOrWhiteSpace(status) ? "all" : status.Trim().ToLowerInvariant();
        var sup = string.IsNullOrWhiteSpace(supplier) ? null : supplier.Trim().ToUpperInvariant();
        var pay = string.IsNullOrWhiteSpace(payment) || string.Equals(payment.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : payment.Trim().ToUpperInvariant();
        var paySt = string.IsNullOrWhiteSpace(paymentStatus) ? "all" : paymentStatus.Trim().ToLowerInvariant();

        var clauses = new List<string>
        {
            "b.TGL_TRANS >= @From AND b.TGL_TRANS < @ToNext",
            "COALESCE(TRIM(b.NOREF), '') = ''",
            "UPPER(TRIM(COALESCE(b.KODE, ''))) <> 'PR'",
            "NOT (UPPER(TRIM(b.NOTRANS)) STARTING WITH 'PR')"
        };
        if (qTrim is not null)
        {
            clauses.Add("(UPPER(b.NOTRANS) CONTAINING @Q OR UPPER(b.NAMA_PEMASOK) CONTAINING @Q OR UPPER(b.KODE_PEMASOK) CONTAINING @Q)");
        }
        if (sup is not null) clauses.Add("UPPER(TRIM(COALESCE(b.KODE_PEMASOK, ''))) = @Sup");
        if (pay is not null) clauses.Add("UPPER(TRIM(COALESCE(b.CARA_BAYAR, ''))) = @Pay");
        if (st == "po") clauses.Add("COALESCE(b.STATUS_BELI, 0) = 0");
        else if (st == "received") clauses.Add("COALESCE(b.STATUS_BELI, 0) = 1");
        if (paySt == "lunas") clauses.Add("COALESCE(b.STATUS_TERBAYAR, 1) = 1");
        else if (paySt == "hutang") clauses.Add("COALESCE(b.STATUS_TERBAYAR, 1) = 0");

        var where = string.Join(" AND ", clauses);
        var param = new { From = dFrom, ToNext = dTo.AddDays(1), Q = qTrim, Sup = sup, Pay = pay };

        int total = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM TRANS_BELI b WHERE {where}", param);
        var summary = await conn.QueryFirstAsync<dynamic>($"""
            SELECT
                SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 0 THEN 1 ELSE 0 END) AS PO_COUNT,
                SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 1 THEN 1 ELSE 0 END) AS RECEIVED_COUNT,
                COALESCE(SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 0 THEN COALESCE(b.POTONGAN, 0) ELSE 0 END), 0) AS PO_POTONGAN,
                COALESCE(SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 0 THEN COALESCE(b.BIAYA_LAIN, 0) ELSE 0 END), 0) AS PO_BIAYA,
                COALESCE(SUM(CASE WHEN COALESCE(b.STATUS_BELI, 0) = 1 THEN COALESCE(b.JML_BAYAR, 0) ELSE 0 END), 0) AS RECEIVED_TOTAL,
                COALESCE(SUM(COALESCE(b.JML_BAYAR, 0)), 0) AS TOTAL_BAYAR
            FROM TRANS_BELI b
            WHERE {where}
            """, param);

        var poDetilTotal = await conn.ExecuteScalarAsync<decimal>($"""
            SELECT COALESCE(SUM(COALESCE(d.SUBTOTAL, COALESCE(d.QTY, 0) * COALESCE(d.HRG_BELI, 0))), 0)
            FROM TRANS_BELI b
            JOIN TRANS_BELI_DETIL d ON d.NOTRANS = b.NOTRANS
            WHERE {where} AND COALESCE(b.STATUS_BELI, 0) = 0
            """, param);

        decimal poTotal = Math.Max(0m, poDetilTotal - Convert.ToDecimal(summary.PO_POTONGAN) + Convert.ToDecimal(summary.PO_BIAYA));
        decimal receivedTotal = Convert.ToDecimal(summary.RECEIVED_TOTAL);
        decimal totalBeli = poTotal + receivedTotal;

        var totalHutang = await conn.ExecuteScalarAsync<decimal>("SELECT COALESCE(SUM(JML_SALDO), 0) FROM VIEW_HUTANG");

        string pDir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
        string pOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"b.NOTRANS {pDir}",
            "col2" => $"b.TGL_TRANS {pDir}, b.NOTRANS {pDir}",
            "col3" => $"COALESCE(b.NAMA_PEMASOK, '') {pDir}, b.NOTRANS DESC",
            "col4" => $"COALESCE(b.CARA_BAYAR, '') {pDir}, b.NOTRANS DESC",
            "col5" => $"COALESCE(b.JML_BAYAR, 0) {pDir}, b.NOTRANS DESC",
            "col6" => $"COALESCE(b.STATUS_BELI, 0) {pDir}, b.NOTRANS DESC",
            _ => "b.TGL_TRANS DESC, b.NOTRANS DESC"
        };

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip}
                TRIM(b.NOTRANS) AS NOTRANS,
                TRIM(b.NOFAKTUR) AS NOFAKTUR,
                b.TGL_TRANS,
                TRIM(b.KODE_PEMASOK) AS KODE_PEMASOK,
                TRIM(b.NAMA_PEMASOK) AS NAMA_PEMASOK,
                TRIM(b.CARA_BAYAR) AS CARA_BAYAR,
                COALESCE(b.STATUS_BELI, 0) AS STATUS_BELI,
                COALESCE(b.JML_BAYAR, 0) AS JML_BAYAR,
                CASE
                    WHEN COALESCE(b.JML_BAYAR, 0) > 0 THEN COALESCE(b.JML_BAYAR, 0)
                    ELSE COALESCE((
                        SELECT SUM(COALESCE(d.SUBTOTAL, COALESCE(d.QTY, 0) * COALESCE(d.HRG_BELI, 0)))
                        FROM TRANS_BELI_DETIL d
                        WHERE d.NOTRANS = b.NOTRANS
                    ), 0) - COALESCE(b.POTONGAN, 0) + COALESCE(b.BIAYA_LAIN, 0)
                END AS TOTAL_TRANS,
                COALESCE(b.STATUS_TERBAYAR, 1) AS STATUS_TERBAYAR
            FROM TRANS_BELI b
            WHERE {where}
            ORDER BY {pOrderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, new
        {
            Total = total,
            Page = page,
            Limit = limit,
            TotalPages = Math.Max(1, (int)Math.Ceiling(total / (double)limit)),
            HasMore = page * limit < total,
            PoCount = Convert.ToInt32(summary.PO_COUNT ?? 0),
            PoTotal = poTotal,
            ReceivedCount = Convert.ToInt32(summary.RECEIVED_COUNT ?? 0),
            ReceivedTotal = receivedTotal,
            TotalBeli = totalBeli,
            TotalHutang = totalHutang
        }));
    }

    [HttpGet("purchasing/receipts/{notrans}")]
    public async Task<IActionResult> GetPurchaseDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N",
            new { N = notrans.Trim() });
        if (header is null)
            return NotFound(ApiResponse<object>.Fail("Transaksi pembelian tidak ditemukan."));

        var items = await conn.QueryAsync(
            "SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN",
            new { N = notrans.Trim() });
        var installments = await conn.QueryAsync(
            "SELECT * FROM TRANS_BELI_CICILAN WHERE TRIM(NOTRANS) = @N ORDER BY SETORANKE",
            new { N = notrans.Trim() });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items, Installments = installments }));
    }

    [HttpGet("purchasing/receipts/{notrans}/pdf")]
    public async Task<IActionResult> GetPurchasePdf(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 NAMA_PERUSAHAAN, ALAMAT, KOTA, TELP FROM SETING");
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N", new { N = notrans.Trim() });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Transaksi pembelian tidak ditemukan."));
        var items = (await conn.QueryAsync("SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = notrans.Trim() })).ToList();

        var id = CultureInfo.GetCultureInfo("id-ID");
        string store = Convert.ToString(seting?.NAMA_PERUSAHAAN)?.Trim() ?? "TOKO";
        string alamat = $"{Convert.ToString(seting?.ALAMAT)?.Trim()} {Convert.ToString(seting?.KOTA)?.Trim()}".Trim();
        string telp = Convert.ToString(seting?.TELP)?.Trim() ?? "";
        string no = Convert.ToString(header.NOTRANS)?.Trim() ?? notrans.Trim();
        string noref = Convert.ToString(header.NOREF)?.Trim() ?? "";
        int stBeli = header.STATUS_BELI is null or DBNull ? 1 : Convert.ToInt32(header.STATUS_BELI);
        string title = !string.IsNullOrWhiteSpace(noref) ? "BUKTI RETUR PEMBELIAN" : (stBeli == 0 ? "PURCHASE ORDER (PO)" : "PENERIMAAN BARANG (GRN)");
        string tgl = header.TGL_TRANS is null or DBNull ? "-" : Convert.ToDateTime(header.TGL_TRANS).ToString("dd MMM yyyy", id);
        string sup = $"{Convert.ToString(header.KODE_PEMASOK)?.Trim()} - {Convert.ToString(header.NAMA_PEMASOK)?.Trim()}".Trim(' ', '-');
        string faktur = Convert.ToString(header.NOFAKTUR)?.Trim() ?? "-";
        string cb = Convert.ToString(header.CARA_BAYAR)?.Trim() ?? "Tunai";
        decimal pot = header.POTONGAN is null or DBNull ? 0m : Convert.ToDecimal(header.POTONGAN);
        decimal biaya = header.BIAYA_LAIN is null or DBNull ? 0m : Convert.ToDecimal(header.BIAYA_LAIN);
        decimal sumItems = items.Sum(x => x.SUBTOTAL is null or DBNull ? 0m : Convert.ToDecimal(x.SUBTOTAL));
        decimal grandTotal = Math.Max(0, sumItems - pot + biaya);

        QuestPDF.Settings.License = LicenseType.Community;
        var doc = Document.Create(c =>
        {
            c.Page(p =>
            {
                p.Size(PageSizes.A4);
                p.Margin(14, Unit.Millimetre);
                p.DefaultTextStyle(t => t.FontSize(9).FontColor(Colors.Black));
                p.Header().Column(col =>
                {
                    col.Item().Row(r =>
                    {
                        r.RelativeItem().Column(l =>
                        {
                            l.Item().Text(store).FontSize(14).Bold();
                            if (!string.IsNullOrEmpty(alamat)) l.Item().Text(alamat).FontSize(8).FontColor(Colors.Grey.Darken2);
                            if (!string.IsNullOrEmpty(telp)) l.Item().Text($"Telp: {telp}").FontSize(8).FontColor(Colors.Grey.Darken2);
                        });
                        r.ConstantItem(210).AlignRight().Column(rr =>
                        {
                            rr.Item().AlignRight().Text(title).FontSize(12).Bold();
                            rr.Item().AlignRight().Text($"No: {no}").Bold();
                            rr.Item().AlignRight().Text($"Tanggal: {tgl}");
                        });
                    });
                    col.Item().PaddingVertical(6).LineHorizontal(1).LineColor(Colors.Grey.Medium);
                    col.Item().Row(r =>
                    {
                        r.RelativeItem().Text($"Pemasok: {sup}");
                        r.ConstantItem(180).AlignRight().Text($"No. Faktur: {faktur} · {cb}");
                    });
                    col.Item().PaddingBottom(6);
                });
                p.Content().Column(col =>
                {
                    col.Item().Table(t =>
                    {
                        t.ColumnsDefinition(cd =>
                        {
                            cd.ConstantColumn(26);
                            cd.ConstantColumn(80);
                            cd.RelativeColumn();
                            cd.ConstantColumn(55);
                            cd.ConstantColumn(55);
                            cd.ConstantColumn(82);
                            cd.ConstantColumn(88);
                        });
                        t.Header(h =>
                        {
                            static void Th(IContainer x, string s, bool right = false)
                            {
                                var e = x.Background(Colors.Grey.Lighten3).Padding(4);
                                (right ? e.AlignRight() : e).Text(s).Bold().FontSize(8);
                            }
                            Th(h.Cell(), "No"); Th(h.Cell(), "PLU"); Th(h.Cell(), "Nama Barang");
                            Th(h.Cell(), "Satuan"); Th(h.Cell(), "Qty", true); Th(h.Cell(), "Hrg Beli", true); Th(h.Cell(), "Subtotal", true);
                        });
                        int idx = 1;
                        foreach (var it in items)
                        {
                            var bg = idx % 2 == 0 ? Colors.Grey.Lighten5 : Colors.White;
                            decimal qty = it.QTY is null or DBNull ? 0m : Convert.ToDecimal(it.QTY);
                            decimal hrg = it.HRG_BELI is null or DBNull ? 0m : Convert.ToDecimal(it.HRG_BELI);
                            decimal sub = it.SUBTOTAL is null or DBNull ? qty * hrg : Convert.ToDecimal(it.SUBTOTAL);
                            string kdBrg = Convert.ToString(it.KODE_BARANG)?.Trim() ?? "";
                            string nmBrg = Convert.ToString(it.NAMA_BARANG)?.Trim() ?? "";
                            string satBrg = Convert.ToString(it.SATUAN_BELI ?? it.SATUAN)?.Trim() ?? "";
                            t.Cell().Background(bg).Padding(3).Text($"{idx++}").FontSize(8);
                            t.Cell().Background(bg).Padding(3).Text(kdBrg).FontSize(8);
                            t.Cell().Background(bg).Padding(3).Text(nmBrg).FontSize(8);
                            t.Cell().Background(bg).Padding(3).Text(satBrg).FontSize(8);
                            t.Cell().Background(bg).Padding(3).AlignRight().Text($"{qty:N0}").FontSize(8);
                            t.Cell().Background(bg).Padding(3).AlignRight().Text($"Rp {hrg.ToString("N0", id)}").FontSize(8);
                            t.Cell().Background(bg).Padding(3).AlignRight().Text($"Rp {sub.ToString("N0", id)}").FontSize(8);
                        }
                    });
                    col.Item().PaddingTop(8).AlignRight().Column(tot =>
                    {
                        tot.Item().Text($"Subtotal: Rp {sumItems.ToString("N0", id)}");
                        if (pot > 0) tot.Item().Text($"Potongan: -Rp {pot.ToString("N0", id)}");
                        if (biaya > 0) tot.Item().Text($"Biaya Lain: Rp {biaya.ToString("N0", id)}");
                        tot.Item().PaddingTop(2).Text($"TOTAL: Rp {grandTotal.ToString("N0", id)}").Bold().FontSize(11);
                    });
                    col.Item().PaddingTop(26).Row(sig =>
                    {
                        sig.RelativeItem().AlignCenter().Text("Pembuat / Admin\n\n\n( ____________ )");
                        sig.RelativeItem().AlignCenter().Text("Pemasok\n\n\n( ____________ )");
                        sig.RelativeItem().AlignCenter().Text("Penerima Gudang\n\n\n( ____________ )");
                    });
                });
                p.Footer().AlignRight().Text(x => { x.Span("Halaman "); x.CurrentPageNumber(); x.Span(" / "); x.TotalPages(); });
            });
        });

        return File(doc.GeneratePdf(), "application/pdf", $"pembelian_{no}.pdf");
    }

    [HttpGet("purchasing/low-stock-suggestions")]
    public async Task<IActionResult> GetLowStockSuggestions(
        [FromQuery] string? supplier = null,
        [FromQuery] string? divisi = null,
        [FromQuery] string? kelompok = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var clauses = new List<string>
        {
            "COALESCE(AKTIF, 1) = 1",
            "COALESCE(STOK_MIN, 0) > 0",
            "COALESCE(STOK_AKHIR, 0) <= COALESCE(STOK_MIN, 0)"
        };
        if (!string.IsNullOrWhiteSpace(supplier)) clauses.Add("UPPER(TRIM(COALESCE(PEMASOK, ''))) = UPPER(@Sup)");
        if (!string.IsNullOrWhiteSpace(divisi)) clauses.Add("UPPER(TRIM(COALESCE(DIVISI, ''))) = UPPER(@Div)");
        if (!string.IsNullOrWhiteSpace(kelompok)) clauses.Add("UPPER(TRIM(COALESCE(KELOMPOK, ''))) = UPPER(@Kel)");

        var rows = await conn.QueryAsync($"""
            SELECT FIRST 200
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(NAMA_BARANG) AS NAMA_BARANG,
                TRIM(COALESCE(SATUAN, 'PCS')) AS SATUAN,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(STOK_MIN, 0) AS STOK_MIN,
                CASE WHEN COALESCE(STOK_MIN, 0) - COALESCE(STOK_AKHIR, 0) > 0
                     THEN COALESCE(STOK_MIN, 0) - COALESCE(STOK_AKHIR, 0)
                     ELSE 1 END AS SUGGEST_QTY
            FROM BARANG
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY (COALESCE(STOK_MIN, 0) - COALESCE(STOK_AKHIR, 0)) DESC, NAMA_BARANG ASC
            """, new { Sup = supplier?.Trim(), Div = divisi?.Trim(), Kel = kelompok?.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    public sealed record BulkReceiveRequest(List<string> NotransList, string? KodeGudang = null);
    public sealed record BatchPayItem(string Notrans, int SetoranKe, decimal JmlBayar, decimal Potongan = 0m, string? Keterangan = null);
    public sealed record BatchPayRequest(List<BatchPayItem> Items);

    [HttpPost("purchasing/orders/bulk-receive")]
    [RequireMenu("MN0027")]
    public async Task<IActionResult> BulkReceiveOrders([FromBody] BulkReceiveRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        int received = 0, skipped = 0;
        foreach (var raw in (req.NotransList ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var no = raw?.Trim() ?? "";
            if (string.IsNullOrEmpty(no)) continue;
            try
            {
                await _svc.ReceiveOrderAsync(no, req.KodeGudang, kdKar, nmKar);
                received++;
            }
            catch { skipped++; }
        }
        return Ok(ApiResponse<object>.Ok(new { Received = received, Skipped = skipped }));
    }

    [HttpDelete("purchasing/orders/{notrans}")]
    [RequireMenu("MN0026")]
    public async Task<IActionResult> DeletePendingOrder(string notrans)
    {
        var no = notrans.Trim();
        var userId = User.Identity?.Name ?? "API";
        var ok = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 COALESCE(STATUS_BELI, 1) AS ST FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
                new { N = no }, tx);
            if (row is null) return -1;
            if (Convert.ToInt32(row.ST) != 0) return 0; // Already received — immutable!
            await conn.ExecuteAsync("DELETE FROM TRANS_BELI_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = no }, tx);
            await conn.ExecuteAsync("DELETE FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = no }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, no, $"Hapus PO Menunggu : {no}", "Delete");
            return 1;
        });
        if (ok == -1) return NotFound(ApiResponse<object>.Fail($"PO '{no}' tidak ditemukan."));
        if (ok == 0) return Conflict(ApiResponse<object>.Fail("Pembelian yang sudah diterima tidak boleh dihapus. Gunakan Retur Pembelian."));
        return Ok(ApiResponse<object>.Ok(new { Deleted = true, Notrans = no }));
    }

    [HttpGet("purchasing/payables")]
    [RequireMenu("MN0059")]
    public async Task<IActionResult> GetPayables([FromQuery] string? supplier = null, [FromQuery] string? status = "unpaid")
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(supplier))
            clauses.Add("UPPER(TRIM(COALESCE(KODE_PEMASOK, ''))) = UPPER(@Sup)");
        var st = string.IsNullOrWhiteSpace(status) ? "unpaid" : status.Trim().ToLowerInvariant();
        if (st == "unpaid") clauses.Add("COALESCE(JML_SALDO, 0) > 0");
        else if (st == "paid") clauses.Add("COALESCE(JML_SALDO, 0) = 0");
        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : "";
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync(
            $"SELECT * FROM VIEW_HUTANG {where} ORDER BY TGL_TRANS DESC",
            new { Sup = supplier?.Trim() })));
    }

    [HttpGet("purchasing/payables/by-supplier/{kodePemasok}")]
    [RequireMenu("MN0059")]
    public async Task<IActionResult> GetPayablesBySupplier(string kodePemasok)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = await conn.QueryAsync("""
            SELECT TRIM(c.NOTRANS) AS NOTRANS, b.TGL_TRANS, c.SETORANKE, c.TGLSETOR,
                   COALESCE(c.JMLBAYAR, 0) AS JMLBAYAR,
                   COALESCE(c.JMLTERBAYAR, 0) AS JMLTERBAYAR,
                   (COALESCE(c.JMLBAYAR, 0) - COALESCE(c.JMLTERBAYAR, 0)) AS KEKURANGAN
            FROM TRANS_BELI_CICILAN c
            INNER JOIN TRANS_BELI b ON TRIM(b.NOTRANS) = TRIM(c.NOTRANS)
            WHERE COALESCE(c.TERBAYAR, 0) = 0
              AND UPPER(TRIM(COALESCE(b.KODE_PEMASOK, ''))) = UPPER(@Sup)
            ORDER BY c.TGLSETOR ASC, c.NOTRANS ASC, c.SETORANKE ASC
            """, new { Sup = kodePemasok.Trim() });
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpPost("purchasing/payables/batch-pay")]
    [RequireMenu("MN0028")]
    public async Task<IActionResult> BatchPayPayables([FromBody] BatchPayRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        int paid = 0;
        foreach (var it in req.Items ?? [])
        {
            if (it.JmlBayar <= 0) continue;
            await _svc.PayPayableAsync(it.Notrans, new InstallmentPayRequest
            {
                SetoranKe = it.SetoranKe,
                JmlBayar = it.JmlBayar,
                Potongan = it.Potongan,
                Keterangan = it.Keterangan
            }, kdKar, nmKar);
            paid++;
        }
        return Ok(ApiResponse<object>.Ok(new { Paid = paid }));
    }

    [HttpPost("purchasing/payables/{notrans}/pay")]
    [RequireMenu("MN0028")]
    public async Task<IActionResult> PayPayable(string notrans, [FromBody] InstallmentPayRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.PayPayableAsync(notrans, req, kdKar, nmKar)));
    }

    [HttpPost("purchasing/returns")]
    [RequireMenu("MN0031")]
    public async Task<IActionResult> CreatePurchaseReturn([FromBody] PurchaseReturnRequest req)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
            return Ok(ApiResponse<object>.Ok(await _svc.CreatePurchaseReturnAsync(req, kdKar, nmKar)));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpGet("purchasing/returns/{notrans}")]
    [RequireMenu("MN0110")]
    public async Task<IActionResult> GetPurchaseReturnDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N AND (UPPER(TRIM(COALESCE(KODE, ''))) = 'PR' OR COALESCE(TRIM(NOREF), '') <> '')",
            new { N = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail("Bukti retur pembelian tidak ditemukan."));
        var items = await conn.QueryAsync("SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN", new { N = no });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpGet("purchasing/giro")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> GetGiro()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM TRANS_BG ORDER BY JATUH_TEMPO DESC")));
    }

    [HttpPost("purchasing/giro")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> CreateGiro([FromBody] GiroRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            INSERT INTO TRANS_BG (NO_BG, JML_BG, TGL_PROSES, JATUH_TEMPO, NOREF, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN)
            VALUES (@Bg, @Jml, CURRENT_DATE, @Jt, @Ref, @Ket, @KdKar, @NmKar)
            """, new { Bg = req.NoBg, Jml = req.JmlBg, Jt = req.JatuhTempo.Date, Ref = req.NoRef ?? "", Ket = req.Keterangan ?? "", KdKar = kdKar, NmKar = nmKar });
        return Ok(ApiResponse<object>.Ok(new { req.NoBg, Saved = true }));
    }

    [HttpPut("purchasing/giro/{noBg}")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> UpdateGiro(string noBg, [FromBody] GiroUpdateRequest req)
    {
        var bg = noBg.Trim();
        var userId = User.Identity?.Name ?? "API";
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int rows = await conn.ExecuteAsync("""
                UPDATE TRANS_BG
                SET JML_BG = COALESCE(@Jml, JML_BG),
                    JATUH_TEMPO = COALESCE(@Jt, JATUH_TEMPO),
                    NOREF = COALESCE(@Ref, NOREF),
                    KETERANGAN = COALESCE(@Ket, KETERANGAN)
                WHERE UPPER(TRIM(NO_BG)) = UPPER(@Bg)
                """, new { Bg = bg, Jml = req.JmlBg, Jt = req.JatuhTempo?.Date, Ref = req.NoRef, Ket = req.Keterangan }, tx);
            if (rows > 0)
                await UserLogService.WriteAsync(conn, tx, userId, bg, $"Update Bilyet Giro : {bg} ({req.Keterangan ?? ""})", "Update");
            return rows;
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Bilyet Giro '{bg}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { NoBg = bg, Updated = true }));
    }

    [HttpDelete("purchasing/giro/{noBg}")]
    [RequireMenu("MN0113")]
    public async Task<IActionResult> DeleteGiro(string noBg)
    {
        var bg = noBg.Trim();
        var userId = User.Identity?.Name ?? "API";
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM TRANS_BG WHERE UPPER(TRIM(NO_BG)) = UPPER(@Bg)", new { Bg = bg }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, bg, $"Hapus Bilyet Giro : {bg}", "Delete");
        });
        return Ok(ApiResponse<object>.Ok(new { Deleted = true, NoBg = bg }));
    }

    [HttpGet("purchasing/consignments")]
    [RequireMenu("MN0036")]
    public async Task<IActionResult> GetConsignmentItems([FromQuery] string? supplier = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        bool hasSup = !string.IsNullOrWhiteSpace(supplier);
        string supFilter = hasSup ? " AND UPPER(TRIM(COALESCE(b.PEMASOK, ''))) = UPPER(@Sup)" : string.Empty;
        var sql = $"""
            SELECT TRIM(b.KODE_BARANG) AS KODE_BARANG, TRIM(b.NAMA_BARANG) AS NAMA_BARANG,
                   TRIM(COALESCE(b.PEMASOK, '')) AS KODE_PEMASOK,
                   TRIM(COALESCE(p.NAMA_PEMASOK, '')) AS NAMA_PEMASOK,
                   COALESCE(b.STOK_MASUK, 0) AS STOK_MASUK, COALESCE(b.STOK_KELUAR, 0) AS STOK_KELUAR,
                   COALESCE(b.STOK_AKHIR, 0) AS STOK_AKHIR, COALESCE(b.HRG_BELI, 0) AS HRG_BELI,
                   COALESCE(b.HRG_JUAL, 0) AS HRG_JUAL
            FROM BARANG b
            LEFT JOIN PEMASOK p ON TRIM(p.KODE_PEMASOK) = TRIM(b.PEMASOK)
            WHERE COALESCE(b.KONSINYASI, 0) = 1{supFilter}
            ORDER BY b.NAMA_BARANG
            """;
        var rows = hasSup
            ? await conn.QueryAsync(sql, new { Sup = supplier!.Trim() })
            : await conn.QueryAsync(sql);
        return Ok(ApiResponse<object>.Ok(rows));
    }

    [HttpPost("purchasing/consignments/settle")]
    [RequireMenu("MN0038")]
    public async Task<IActionResult> SettleConsignment([FromBody] ConsignmentSettleRequest req)
    {
        if (req.Nominal <= 0m) return BadRequest(ApiResponse<object>.Fail("Nominal settlement harus > 0."));
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        var kp = req.KodePemasok.Trim();

        var notrans = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var prefik = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_PETTY) FROM SETING", transaction: tx) ?? "PC";
            var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PETTY_CASH_ID, 1) FROM RDB$DATABASE", transaction: tx);
            string no = $"{prefik}KN{tid:D6}";
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            string ket = string.IsNullOrWhiteSpace(req.Keterangan) ? $"Settlement Konsinyasi Pemasok {kp}" : req.Keterangan.Trim();

            await conn.ExecuteAsync("""
                INSERT INTO PETTY_CASH (NOTRANS, KODE, KELOMPOK, TGL_INPUT, NOINVOICE, JENIS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KAS_MASUK, KAS_KELUAR, JENIS_BIAYA, TGL, PERIODE)
                VALUES (@No, @Kd, @Kel, CURRENT_DATE, @Inv, 'Keluar', @KdKar, @NmKar, @Ket, 0, @Nom, 'Konsinyasi', CURRENT_DATE, @Per)
                """, new { No = no, Kd = prefik, Kel = req.KelompokKas, Inv = kp, KdKar = kdKar, NmKar = nmKar, Ket = ket, Nom = req.Nominal, Per = periode }, tx);
            await UserLogService.WriteAsync(conn, tx, kdKar, no, ket, "Insert");
            return no;
        });
        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, KodePemasok = kp, Nominal = req.Nominal }));
    }

    // ==================== INVENTORI, MUTASI GUDANG/CABANG, PROMO, VOUCHER ====================
    [HttpGet("inventory/adjustments")]
    [RequireMenu("MN0064")]
    public async Task<IActionResult> GetAdjustments([FromQuery] int limit = 100)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 500);
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync($"SELECT FIRST {limit} * FROM PENYESUAIAN_STOK ORDER BY TGL_TRANS DESC, NOTRANS DESC")));
    }

    [HttpGet("inventory/adjustments/{notrans}")]
    [RequireMenu("MN0064")]
    public async Task<IActionResult> GetAdjustmentDetail(string notrans)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var no = notrans.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM PENYESUAIAN_STOK WHERE TRIM(NOTRANS) = @No", new { No = no });
        if (header is null) return NotFound(ApiResponse<object>.Fail($"Penyesuaian '{no}' tidak ditemukan."));
        var items = await conn.QueryAsync("SELECT * FROM PENYESUAIAN_STOK_DETIL WHERE TRIM(NOTRANS) = @No ORDER BY URUTAN", new { No = no });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpPost("inventory/adjustments")]
    [RequireMenu("MN0047")]
    public async Task<IActionResult> CreateAdjustment([FromBody] StockAdjustmentRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreateStockAdjustmentAsync(req, kdKar, nmKar)));
    }

    [HttpGet("inventory/warehouse-mutations")]
    [RequireMenu("MN0042")]
    public async Task<IActionResult> GetWarehouseMutations([FromQuery] int limit = 100)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 500);
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync($"SELECT FIRST {limit} * FROM MUTASI_STOK ORDER BY TGL_MUTASI DESC, KODE_MUTASI DESC")));
    }

    [HttpGet("inventory/warehouse-mutations/{kodeMutasi}")]
    [RequireMenu("MN0042")]
    public async Task<IActionResult> GetWarehouseMutationDetail(string kodeMutasi)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var km = kodeMutasi.Trim();
        var header = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM MUTASI_STOK WHERE TRIM(KODE_MUTASI) = @Km", new { Km = km });
        if (header is null) return NotFound(ApiResponse<object>.Fail($"Mutasi gudang '{km}' tidak ditemukan."));
        var items = await conn.QueryAsync("SELECT * FROM MUTASI_STOK_DETIL WHERE TRIM(KODE_MUTASI) = @Km", new { Km = km });
        return Ok(ApiResponse<object>.Ok(new { Header = header, Items = items }));
    }

    [HttpPost("inventory/warehouse-mutations")]
    [RequireMenu("MN0042")]
    public async Task<IActionResult> MutateWarehouse([FromBody] WarehouseMutationRequest req)
    {
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.MutateWarehouseAsync(req, usrId)));
    }

    [HttpGet("inventory/kartu-stok/{kodeBarang}")]
    [RequireMenu("MN0128")]
    public async Task<IActionResult> GetKartuStok(
        string kodeBarang,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 25,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 200);
        page = Math.Max(1, page);
        int skip = (page - 1) * limit;
        var param = new { K = kodeBarang.Trim() };
        int total = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM KARTU_STOK WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", param);

        string kDir = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase) ? "ASC" : "DESC";
        string kOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"TGL_TRANS {kDir}, TID {kDir}",
            "col2" => $"NOTRANS {kDir}",
            "col3" => $"TID {kDir}",
            "col4" => $"(COALESCE(STOK_MASUK, 0) - COALESCE(STOK_KELUAR, 0)) {kDir}",
            "col5" => $"COALESCE(STOK_AKHIR, 0) {kDir}",
            _ => "TID DESC"
        };

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip} * FROM KARTU_STOK
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K) ORDER BY {kOrderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, page, limit)));
    }

    [HttpGet("inventory/gudang-stock")]
    public async Task<IActionResult> GetGudangStock(
        [FromQuery] string? gudang = null,
        [FromQuery] string? q = null,
        [FromQuery] int page = 1,
        [FromQuery] int limit = 25,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        limit = Math.Clamp(limit, 1, 200);
        page = Math.Max(1, page);
        int skip = (page - 1) * limit;

        string gDir = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";
        string bOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"KODE_BARANG {gDir}",
            "col2" => $"NAMA_BARANG {gDir}",
            "col3" => $"KODE_BARANG {gDir}",
            "col4" => $"COALESCE(STOK_AKHIR, 0) {gDir}",
            "col5" => $"COALESCE(SATUAN, '') {gDir}",
            _ => "NAMA_BARANG ASC"
        };
        string sOrderBy = sortBy?.ToLowerInvariant() switch
        {
            "col1" => $"s.KODE_BARANG {gDir}",
            "col2" => $"b.NAMA_BARANG {gDir}",
            "col3" => $"COALESCE(s.KODE_GUDANG, '') {gDir}",
            "col4" => $"COALESCE(s.STOK_AKHIR, 0) {gDir}",
            "col5" => $"COALESCE(b.SATUAN, '') {gDir}",
            _ => "b.NAMA_BARANG ASC"
        };

        var whereClauses = new List<string> { "1=1" };
        if (!string.IsNullOrWhiteSpace(gudang))
            whereClauses.Add("TRIM(s.KODE_GUDANG) = @G");
        if (!string.IsNullOrWhiteSpace(q))
            whereClauses.Add("(UPPER(b.NAMA_BARANG) CONTAINING @Q OR UPPER(s.KODE_BARANG) CONTAINING @Q)");

        var where = string.Join(" AND ", whereClauses);
        var param = new
        {
            G = string.IsNullOrWhiteSpace(gudang) ? null : gudang.Trim(),
            Q = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToUpperInvariant()
        };

        int total = await conn.ExecuteScalarAsync<int>($"""
            SELECT COUNT(*) FROM STOK_BARANG_GUDANG s
            LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(s.KODE_BARANG)
            WHERE {where}
            """, param);

        if (total == 0)
        {
            // Fallback ke BARANG.STOK_AKHIR jika tabel STOK_BARANG_GUDANG tidak aktif/kosong di database legacy
            var bClauses = new List<string> { "COALESCE(AKTIF, 1) = 1" };
            if (!string.IsNullOrWhiteSpace(q))
                bClauses.Add("(UPPER(NAMA_BARANG) CONTAINING @Q OR UPPER(KODE_BARANG) CONTAINING @Q)");
            var bWhere = string.Join(" AND ", bClauses);
            int bTotal = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM BARANG WHERE {bWhere}", new { Q = param.Q });
            var bRows = await conn.QueryAsync($"""
                SELECT FIRST {limit} SKIP {skip}
                    TRIM(KODE_BARANG) AS KODE_BARANG,
                    TRIM(NAMA_BARANG) AS NAMA_BARANG,
                    'UTAMA' AS KODE_GUDANG,
                    COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                    TRIM(SATUAN) AS SATUAN
                FROM BARANG
                WHERE {bWhere}
                ORDER BY {bOrderBy}
                """, new { Q = param.Q });
            return Ok(ApiResponse<object>.Ok(bRows, PagedMeta.Create(bTotal, page, limit)));
        }

        var rows = await conn.QueryAsync($"""
            SELECT FIRST {limit} SKIP {skip}
                TRIM(s.KODE_BARANG) AS KODE_BARANG,
                TRIM(b.NAMA_BARANG) AS NAMA_BARANG,
                TRIM(s.KODE_GUDANG) AS KODE_GUDANG,
                COALESCE(s.STOK_AKHIR, 0) AS STOK_AKHIR,
                TRIM(b.SATUAN) AS SATUAN
            FROM STOK_BARANG_GUDANG s
            LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(s.KODE_BARANG)
            WHERE {where}
            ORDER BY {sOrderBy}
            """, param);
        return Ok(ApiResponse<object>.Ok(rows, PagedMeta.Create(total, page, limit)));
    }

    [HttpGet("inventory/branch-mutations")]
    [RequireMenu("MN0043")]
    public async Task<IActionResult> GetBranchMutations()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT FIRST 100 * FROM MUTASI_CABANG ORDER BY TID DESC")));
    }

    [HttpPost("inventory/branch-mutations")]
    [RequireMenu("MN0043")]
    public async Task<IActionResult> CreateBranchMutation([FromBody] BranchMutationRequest req)
    {
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "admin";
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        return Ok(ApiResponse<object>.Ok(await _svc.CreateBranchMutationAsync(req, usrId, kdKar)));
    }

    [HttpPut("inventory/branch-mutations/{kodeMutasi}/receive")]
    [RequireMenu("MN0045")]
    public async Task<IActionResult> ReceiveBranchMutation(string kodeMutasi)
    {
        var km = kodeMutasi.Trim();
        var userId = User.Identity?.Name ?? "API";
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int rows = await conn.ExecuteAsync(
                "UPDATE MUTASI_CABANG SET STATUS = 'Diterima' WHERE UPPER(TRIM(KODE_MUTASI)) = UPPER(@Km)",
                new { Km = km }, tx);
            if (rows > 0)
                await UserLogService.WriteAsync(conn, tx, userId, km, $"Konfirmasi Terima Mutasi Cabang {km}", "Update");
            return rows;
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Mutasi cabang '{km}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { KodeMutasi = km, Status = "Diterima" }));
    }

    [HttpGet("inventory/promos")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> GetPromos()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var qtyDiskon = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_JUMLAH");
        var promo = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_PROMO");
        var total = await conn.QueryAsync("SELECT * FROM BARANG_DISKON_TOTAL");
        var bonus = await conn.QueryAsync("SELECT * FROM BARANG_BONUS");
        return Ok(ApiResponse<object>.Ok(new
        {
            DiskonJumlah = qtyDiskon,
            DiskonPromo = promo,
            DiskonTotal = total,
            BarangBonus = bonus,
            qtyDiscounts = qtyDiskon,
            promoDiscounts = promo,
            totalDiscounts = total,
            bonusItems = bonus
        }));
    }

    [HttpPost("inventory/promos/qty")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> CreateQtyPromo([FromBody] PromoQtyRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            INSERT INTO BARANG_DISKON_JUMLAH (KODE_BARANG, OPERATOR, JUMLAH, JENIS_DISKON, POTONGAN_RP, POTONGAN_PERSEN, HARGA_SATUAN, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
            VALUES (@Kb, @Op, @Jml, @Jns, @Rp, @Prs, @Hrg, @Jp, @Dt, @St, @Dj, @Sj, @Status)
            """, new
        {
            Kb = req.KodeBarang.Trim(), Op = req.Operator, Jml = req.Jumlah, Jns = req.JenisDiskon,
            Rp = req.PotonganRp, Prs = req.PotonganPersen, Hrg = req.HargaSatuan, Jp = req.JenisPeriode,
            Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status
        });
        return Ok(ApiResponse<object>.Ok(new { Saved = true }));
    }

    [HttpPut("inventory/promos/qty/{kodeBarang}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpdateQtyPromo(string kodeBarang, [FromBody] PromoQtyRequest req)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("""
            UPDATE BARANG_DISKON_JUMLAH
            SET OPERATOR = @Op, JUMLAH = @Jml, JENIS_DISKON = @Jns, POTONGAN_RP = @Rp,
                POTONGAN_PERSEN = @Prs, HARGA_SATUAN = @Hrg, JENIS_PERIODE = @Jp,
                DARI_TGL = @Dt, SAMPAI_TGL = @St, DARI_JAM = @Dj, SAMPAI_JAM = @Sj, STATUS = @Status
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb)
            """, new
        {
            Kb = kodeBarang.Trim(), Op = req.Operator, Jml = req.Jumlah, Jns = req.JenisDiskon,
            Rp = req.PotonganRp, Prs = req.PotonganPersen, Hrg = req.HargaSatuan, Jp = req.JenisPeriode,
            Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo qty '{kodeBarang}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Saved = true }));
    }

    [HttpDelete("inventory/promos/qty/{kodeBarang}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeleteQtyPromo(string kodeBarang)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_JUMLAH WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb)", new { Kb = kodeBarang.Trim() });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo qty '{kodeBarang}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpPost("inventory/promos/promo")]
    [HttpPut("inventory/promos/promo/{kodePromo?}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpsertPeriodPromo(string? kodePromo, [FromBody] PromoPeriodRequest req)
    {
        string kd = string.IsNullOrWhiteSpace(kodePromo) ? req.KodePromo.Trim() : kodePromo.Trim();
        if (string.IsNullOrWhiteSpace(kd)) return BadRequest(ApiResponse<object>.Fail("Kode promo wajib diisi."));

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("""
                UPDATE OR INSERT INTO BARANG_DISKON_PROMO (KODE_PROMO, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
                VALUES (@Kd, @Jp, @Dt, @St, @Dj, @Sj, @Status)
                MATCHING (KODE_PROMO)
                """, new { Kd = kd, Jp = req.JenisPeriode, Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status }, tx);

            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_PROMO_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            foreach (var it in req.Items)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO BARANG_DISKON_PROMO_ITEM (KODE_PROMO, KODE_BARANG, JENIS_DISKON, POTONGAN_PERSEN, POTONGAN_RP, HARGA_SATUAN)
                    VALUES (@Kd, @Kb, @Jns, @Prs, @Rp, @Hrg)
                    """, new { Kd = kd, Kb = it.KodeBarang.Trim(), Jns = it.JenisDiskon, Prs = it.PotonganPersen, Rp = it.PotonganRp, Hrg = it.HargaSatuan }, tx);
            }
        });
        return Ok(ApiResponse<object>.Ok(new { KodePromo = kd, Saved = true }));
    }

    [HttpDelete("inventory/promos/promo/{kodePromo}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeletePeriodPromo(string kodePromo)
    {
        string kd = kodePromo.Trim();
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_PROMO_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            return await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_PROMO WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo '{kd}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpPost("inventory/promos/total")]
    [HttpPut("inventory/promos/total/{kodePromo?}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpsertTotalPromo(string? kodePromo, [FromBody] PromoTotalRequest req)
    {
        string kd = string.IsNullOrWhiteSpace(kodePromo) ? req.KodePromo.Trim() : kodePromo.Trim();
        if (string.IsNullOrWhiteSpace(kd)) return BadRequest(ApiResponse<object>.Fail("Kode promo wajib diisi."));

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("""
                UPDATE OR INSERT INTO BARANG_DISKON_TOTAL (KODE_PROMO, OPERATOR, NOMINAL, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
                VALUES (@Kd, @Op, @Nom, @Jp, @Dt, @St, @Dj, @Sj, @Status)
                MATCHING (KODE_PROMO)
                """, new { Kd = kd, Op = req.Operator, Nom = req.Nominal, Jp = req.JenisPeriode, Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status }, tx);

            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_TOTAL_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            await conn.ExecuteAsync("""
                INSERT INTO BARANG_DISKON_TOTAL_ITEM (KODE_PROMO, POTONGAN_PERSEN, KODE_BARANG_BONUS)
                VALUES (@Kd, @Prs, @Bonus)
                """, new { Kd = kd, Prs = req.PotonganPersen, Bonus = string.IsNullOrWhiteSpace(req.KodeBarangBonus) ? null : req.KodeBarangBonus.Trim() }, tx);
        });
        return Ok(ApiResponse<object>.Ok(new { KodePromo = kd, Saved = true }));
    }

    [HttpDelete("inventory/promos/total/{kodePromo}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeleteTotalPromo(string kodePromo)
    {
        string kd = kodePromo.Trim();
        int aff = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_TOTAL_ITEM WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
            return await conn.ExecuteAsync("DELETE FROM BARANG_DISKON_TOTAL WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@Kd)", new { Kd = kd }, tx);
        });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo total '{kd}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpPost("inventory/promos/bonus")]
    [HttpPut("inventory/promos/bonus/{kodeBarang?}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> UpsertBonusPromo(string? kodeBarang, [FromBody] PromoBonusRequest req)
    {
        string kb = string.IsNullOrWhiteSpace(kodeBarang) ? req.KodeBarang.Trim() : kodeBarang.Trim();
        if (string.IsNullOrWhiteSpace(kb)) return BadRequest(ApiResponse<object>.Fail("Kode barang wajib diisi."));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO BARANG_BONUS (KODE_BARANG, OPERATOR, JUMLAH, KODE_BARANG_BONUS, HARGA_SATUAN, JENIS_PERIODE, DARI_TGL, SAMPAI_TGL, DARI_JAM, SAMPAI_JAM, STATUS)
            VALUES (@Kb, @Op, @Jml, @Bonus, @Hrg, @Jp, @Dt, @St, @Dj, @Sj, @Status)
            MATCHING (KODE_BARANG)
            """, new
        {
            Kb = kb, Op = req.Operator, Jml = req.Jumlah, Bonus = req.KodeBarangBonus.Trim(), Hrg = req.HargaSatuan,
            Jp = req.JenisPeriode, Dt = req.DariTgl.Date, St = req.SampaiTgl.Date, Dj = TimeSpan.Parse(req.DariJam), Sj = TimeSpan.Parse(req.SampaiJam), req.Status
        });
        return Ok(ApiResponse<object>.Ok(new { KodeBarang = kb, Saved = true }));
    }

    [HttpDelete("inventory/promos/bonus/{kodeBarang}")]
    [RequireMenu("MN0048")]
    public async Task<IActionResult> DeleteBonusPromo(string kodeBarang)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("DELETE FROM BARANG_BONUS WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb)", new { Kb = kodeBarang.Trim() });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Promo bonus '{kodeBarang}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }

    [HttpGet("inventory/vouchers")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> GetVouchers()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT * FROM VOUCHER ORDER BY TGL_MULAI DESC")));
    }

    [HttpPost("inventory/vouchers")]
    [HttpPut("inventory/vouchers/{kodeVoucher?}")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> UpsertVoucher(string? kodeVoucher, [FromBody] VoucherRequest req)
    {
        string kv = string.IsNullOrWhiteSpace(kodeVoucher) ? req.KodeVoucher.Trim() : kodeVoucher.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO VOUCHER (KODE_VOUCHER, NILAI, TGL_MULAI, TGL_AKHIR, JML, DITERBITKAN, PENUKARAN, STATUS)
            VALUES (@K, @N, @M, @A, @J, @J, 0, @S)
            MATCHING (KODE_VOUCHER)
            """, new { K = kv, N = req.Nilai, M = req.TglMulai.Date, A = req.TglAkhir.Date, J = req.Jml, S = req.Status });
        return Ok(ApiResponse<object>.Ok(new { KodeVoucher = kv, Saved = true }));
    }

    [HttpDelete("inventory/vouchers/{kodeVoucher}")]
    [RequireMenu("MN0049")]
    public async Task<IActionResult> DeleteVoucher(string kodeVoucher)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        int aff = await conn.ExecuteAsync("DELETE FROM VOUCHER WHERE UPPER(TRIM(KODE_VOUCHER)) = UPPER(@K)", new { K = kodeVoucher.Trim() });
        return aff == 0 ? NotFound(ApiResponse<object>.Fail($"Voucher '{kodeVoucher}' tidak ditemukan.")) : Ok(ApiResponse<object>.Ok(new { Deleted = true }));
    }
}

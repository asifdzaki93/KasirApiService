using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Reports;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api/cash")]
[Authorize]
public sealed class CashController : ControllerBase
{
    private sealed record PettyCashGroupSummaryItem(
        string Kelompok,
        decimal TotalMasuk,
        decimal TotalKeluar,
        decimal Saldo,
        int JumlahEntri);
    private readonly IFirebirdDbFactory _db;
    private readonly ReportService _reports;

    public CashController(IFirebirdDbFactory db, ReportService reports)
    {
        _db = db;
        _reports = reports;
    }

    [HttpGet("petty-cash/summary")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> GetPettyCashSummary()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT TRIM(COALESCE(KELOMPOK, 'Kantor')) AS KELOMPOK,
                   COALESCE(SUM(COALESCE(KAS_MASUK, 0)), 0) AS TOTAL_MASUK,
                   COALESCE(SUM(COALESCE(KAS_KELUAR, 0)), 0) AS TOTAL_KELUAR,
                   COALESCE(SUM(COALESCE(KAS_MASUK, 0) - COALESCE(KAS_KELUAR, 0)), 0) AS SALDO,
                   COUNT(*) AS JUMLAH_ENTRI
            FROM PETTY_CASH
            GROUP BY 1
            ORDER BY 1
            """)).ToList();

        var groups = rows.Select(r =>
        {
            var dict = (IDictionary<string, object?>)r;
            string kel = dict.TryGetValue("KELOMPOK", out var kv) && kv is not null and not DBNull ? Convert.ToString(kv)?.Trim() ?? "Kantor" : "Kantor";
            decimal tm = dict.TryGetValue("TOTAL_MASUK", out var tmv) && tmv is not null and not DBNull ? Convert.ToDecimal(tmv) : 0m;
            decimal tk = dict.TryGetValue("TOTAL_KELUAR", out var tkv) && tkv is not null and not DBNull ? Convert.ToDecimal(tkv) : 0m;
            decimal sal = dict.TryGetValue("SALDO", out var sv) && sv is not null and not DBNull ? Convert.ToDecimal(sv) : 0m;
            int cnt = dict.TryGetValue("JUMLAH_ENTRI", out var cv) && cv is not null and not DBNull ? Convert.ToInt32(cv) : 0;
            return new PettyCashGroupSummaryItem(string.IsNullOrWhiteSpace(kel) ? "Kantor" : kel, tm, tk, sal, cnt);
        }).ToList();

        decimal totalSaldo = groups.Sum(x => x.Saldo);
        decimal saldoKantor = groups.Where(x => x.Kelompok.Equals("Kantor", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Saldo);
        decimal saldoBank = groups.Where(x => x.Kelompok.Equals("Bank", StringComparison.OrdinalIgnoreCase)).Sum(x => x.Saldo);

        return Ok(ApiResponse<object>.Ok(new
        {
            TotalSaldo = totalSaldo,
            SaldoKantor = saldoKantor,
            SaldoBank = saldoBank,
            Groups = groups
        }));
    }

    [HttpGet("petty-cash/{kelompok}")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> GetPettyCash(
        string kelompok,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null,
        [FromQuery] string? jenis = null,
        [FromQuery] string? search = null) =>
        Ok(ApiResponse<object>.Ok(await _reports.GetPettyCashWithRunningBalanceAsync(kelompok, startDate, endDate, jenis, search)));

    [HttpPost("petty-cash")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> AddPettyCash([FromBody] PettyCashRequest req)
    {
        if (req.Nominal <= 0m)
            return BadRequest(ApiResponse<object>.Fail("Nominal kas harus lebih besar dari 0."));
        if (string.IsNullOrWhiteSpace(req.Kelompok))
            return BadRequest(ApiResponse<object>.Fail("Kelompok kas wajib diisi."));
        if (string.IsNullOrWhiteSpace(req.Keterangan))
            return BadRequest(ApiResponse<object>.Fail("Keterangan transaksi kas wajib diisi."));
        if (!req.Jenis.Equals("Masuk", StringComparison.OrdinalIgnoreCase) && !req.Jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase))
            return BadRequest(ApiResponse<object>.Fail("Jenis kas harus 'Masuk' atau 'Keluar'."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";

        try
        {
            var res = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var (tid, no) = await PettyCashLedgerHelper.InsertEntryAsync(
                    conn, tx,
                    req.Kelompok, req.Jenis, req.Nominal, req.Keterangan,
                    kdKar, nmKar,
                    req.Tgl, req.NoInvoice, req.JenisBiaya, req.JenisNeraca, req.KodePemasok);

                await UserLogService.WriteAsync(conn, tx, kdKar, no,
                    $"Tambah Kas [{req.Kelompok.Trim()}] {req.Jenis} Rp {req.Nominal:N0} - {req.Keterangan.Trim()}", "INSERT");
                return new { Tid = tid, Notrans = no };
            });

            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(res));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ApiResponse<object>.Fail(ex.Message));
        }
    }

    [HttpPut("petty-cash/{tid:long}")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> UpdatePettyCash(long tid, [FromBody] PettyCashUpdateRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Alasan))
            return BadRequest(ApiResponse<object>.Fail("Alasan perubahan transaksi kas wajib diisi untuk audit log."));
        if (req.Nominal <= 0m)
            return BadRequest(ApiResponse<object>.Fail("Nominal kas harus lebih besar dari 0."));
        if (string.IsNullOrWhiteSpace(req.Kelompok) || string.IsNullOrWhiteSpace(req.Keterangan))
            return BadRequest(ApiResponse<object>.Fail("Kelompok dan keterangan kas wajib diisi."));
        if (!req.Jenis.Equals("Masuk", StringComparison.OrdinalIgnoreCase) && !req.Jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase))
            return BadRequest(ApiResponse<object>.Fail("Jenis kas harus 'Masuk' atau 'Keluar'."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        try
        {
            var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var existing = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TID, TRIM(NOTRANS) AS NOTRANS, TRIM(KELOMPOK) AS KELOMPOK, TRIM(PERIODE) AS PERIODE, COALESCE(KAS_MASUK, 0) AS KAS_MASUK, COALESCE(KAS_KELUAR, 0) AS KAS_KELUAR FROM PETTY_CASH WHERE TID = @Tid",
                    new { Tid = tid }, tx)
                    ?? throw new KeyNotFoundException($"Transaksi kas TID #{tid} tidak ditemukan.");

                string oldPeriode = Convert.ToString(existing.PERIODE) ?? string.Empty;
                if (await PettyCashLedgerHelper.IsPeriodClosedAsync(conn, tx, oldPeriode))
                    throw new InvalidOperationException($"Periode '{oldPeriode}' sudah ditutup sehingga transaksi kas tidak dapat diubah.");

                string oldKelompok = Convert.ToString(existing.KELOMPOK) ?? "Kantor";
                string notrans = Convert.ToString(existing.NOTRANS) ?? $"TID#{tid}";
                string newKelompok = req.Kelompok.Trim();
                string jnsNorm = req.Jenis.Equals("Masuk", StringComparison.OrdinalIgnoreCase) ? "Masuk" : "Keluar";
                decimal masuk = jnsNorm == "Masuk" ? req.Nominal : 0m;
                decimal keluar = jnsNorm == "Keluar" ? req.Nominal : 0m;
                DateTime? tgl = req.Tgl?.Date;

                await conn.ExecuteAsync("""
                    UPDATE PETTY_CASH
                    SET KELOMPOK = @Kel,
                        JENIS = @Jns,
                        NOINVOICE = COALESCE(@Inv, NOINVOICE),
                        KETERANGAN = @Ket,
                        KAS_MASUK = @Masuk,
                        KAS_KELUAR = @Keluar,
                        JENIS_BIAYA = @JnsBiaya,
                        JENISNERACA = @JnsNeraca,
                        KODE_PEMASOK = @KdSup,
                        TGL = COALESCE(@Tgl, TGL)
                    WHERE TID = @Tid
                    """, new
                {
                    Tid = tid,
                    Kel = newKelompok,
                    Jns = jnsNorm,
                    Inv = string.IsNullOrWhiteSpace(req.NoInvoice) ? null : req.NoInvoice.Trim(),
                    Ket = req.Keterangan.Trim(),
                    Masuk = masuk,
                    Keluar = keluar,
                    JnsBiaya = (req.JenisBiaya ?? string.Empty).Trim(),
                    JnsNeraca = (req.JenisNeraca ?? string.Empty).Trim(),
                    KdSup = (req.KodePemasok ?? string.Empty).Trim(),
                    Tgl = tgl
                }, tx);

                await PettyCashLedgerHelper.RecalculateGroupBalanceAsync(conn, tx, oldKelompok);
                if (!oldKelompok.Equals(newKelompok, StringComparison.OrdinalIgnoreCase))
                    await PettyCashLedgerHelper.RecalculateGroupBalanceAsync(conn, tx, newKelompok);

                await UserLogService.WriteAsync(conn, tx, kdKar, notrans,
                    $"Ubah Kas [{newKelompok}] {jnsNorm} Rp {req.Nominal:N0} · Alasan: {req.Alasan.Trim()}", "UPDATE");

                return new { Tid = tid, Notrans = notrans, Updated = true };
            });

            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(result));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpDelete("petty-cash/{tid:long}")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> DeletePettyCash(long tid, [FromBody] PettyCashDeleteRequest? req = null, [FromQuery] string? alasan = null)
    {
        string reason = !string.IsNullOrWhiteSpace(req?.Alasan) ? req!.Alasan.Trim() : (alasan ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(reason))
            return BadRequest(ApiResponse<object>.Fail("Alasan penghapusan transaksi kas wajib diisi untuk audit log."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        try
        {
            var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var existing = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TID, TRIM(NOTRANS) AS NOTRANS, TRIM(KELOMPOK) AS KELOMPOK, TRIM(PERIODE) AS PERIODE, TRIM(KETERANGAN) AS KETERANGAN, COALESCE(KAS_MASUK, 0) AS KAS_MASUK, COALESCE(KAS_KELUAR, 0) AS KAS_KELUAR FROM PETTY_CASH WHERE TID = @Tid",
                    new { Tid = tid }, tx)
                    ?? throw new KeyNotFoundException($"Transaksi kas TID #{tid} tidak ditemukan.");

                string oldPeriode = Convert.ToString(existing.PERIODE) ?? string.Empty;
                if (await PettyCashLedgerHelper.IsPeriodClosedAsync(conn, tx, oldPeriode))
                    throw new InvalidOperationException($"Periode '{oldPeriode}' sudah ditutup sehingga transaksi kas tidak dapat dihapus.");

                string oldKelompok = Convert.ToString(existing.KELOMPOK) ?? "Kantor";
                string notrans = Convert.ToString(existing.NOTRANS) ?? $"TID#{tid}";
                decimal nom = Math.Max(Convert.ToDecimal(existing.KAS_MASUK), Convert.ToDecimal(existing.KAS_KELUAR));

                await conn.ExecuteAsync("DELETE FROM PETTY_CASH WHERE TID = @Tid", new { Tid = tid }, tx);
                await PettyCashLedgerHelper.RecalculateGroupBalanceAsync(conn, tx, oldKelompok);
                await UserLogService.WriteAsync(conn, tx, kdKar, notrans,
                    $"Hapus Kas [{oldKelompok}] Rp {nom:N0} · Alasan: {reason}", "DELETE");

                return new { Tid = tid, Notrans = notrans, Deleted = true };
            });

            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(result));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
    }

    [HttpPost("transfers")]
    [RequireMenu("MN0024")]
    public async Task<IActionResult> TransferCash(
        [FromBody] CashTransferRequest? body = null,
        [FromQuery] string? fromKelompok = null,
        [FromQuery] string? toKelompok = null,
        [FromQuery] decimal? nominal = null,
        [FromQuery] string? keterangan = null)
    {
        string from = (body?.FromKelompok ?? fromKelompok ?? string.Empty).Trim();
        string to = (body?.ToKelompok ?? toKelompok ?? string.Empty).Trim();
        decimal nom = body?.Nominal ?? nominal ?? 0m;
        string? rawKet = body?.Keterangan ?? keterangan;
        DateTime? tgl = body?.Tgl;

        if (nom <= 0m) return BadRequest(ApiResponse<object>.Fail("Nominal mutasi harus > 0."));
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            return BadRequest(ApiResponse<object>.Fail("Kelompok kas asal dan tujuan wajib diisi."));
        if (from.Equals(to, StringComparison.OrdinalIgnoreCase))
            return BadRequest(ApiResponse<object>.Fail("Kelompok kas asal dan tujuan tidak boleh sama."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";
        string ket = string.IsNullOrWhiteSpace(rawKet) ? $"Mutasi Kas {from} -> {to}" : rawKet.Trim();

        var res = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var (_, noOut) = await PettyCashLedgerHelper.InsertEntryAsync(
                conn, tx, from, "Keluar", nom, ket, kdKar, nmKar, tgl,
                jenisBiaya: "Mutasi Kas", customPrefixTag: "M1");
            var (_, noIn) = await PettyCashLedgerHelper.InsertEntryAsync(
                conn, tx, to, "Masuk", nom, ket, kdKar, nmKar, tgl,
                noInvoice: noOut, jenisBiaya: "Mutasi Kas", customPrefixTag: "M2");

            await UserLogService.WriteAsync(conn, tx, kdKar, noOut,
                $"Mutasi Kas {from} -> {to} Rp {nom:N0} ({ket})", "INSERT");
            return new { Transferred = nom, From = from, To = to, NotransOut = noOut, NotransIn = noIn };
        });

        MasterCatalogService.InvalidateGlobal();
        return Ok(ApiResponse<object>.Ok(res));
    }

    [HttpGet("deposits")]
    public async Task<IActionResult> GetSetoranKasir(
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null,
        [FromQuery] string? cashier = null,
        [FromQuery] string? status = "all")
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var clauses = new List<string>();
        if (startDate.HasValue) clauses.Add("TGL_MASUK >= @Start");
        if (endDate.HasValue) clauses.Add("TGL_MASUK <= @End");
        if (!string.IsNullOrWhiteSpace(cashier)) clauses.Add("UPPER(TRIM(COALESCE(KODE_KARYAWAN, ''))) = UPPER(@Cashier)");
        var st = (status ?? "all").Trim().ToLowerInvariant();
        if (st == "open") clauses.Add("COALESCE(STATUS, 0) = 1");
        else if (st == "closed") clauses.Add("COALESCE(STATUS, 0) = 0");

        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : string.Empty;
        var sql = $"""
            SELECT FIRST 200 *
            FROM SETORAN_KASIR
            {where}
            ORDER BY TGL_MASUK DESC, JAM_MASUK DESC, NOTRANS DESC
            """;

        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync(sql, new
        {
            Start = startDate?.Date,
            End = endDate?.Date,
            Cashier = cashier?.Trim()
        })));
    }

    [HttpGet("deposits/active")]
    public async Task<IActionResult> GetActiveSetoranShift()
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var active = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1 *
            FROM SETORAN_KASIR
            WHERE COALESCE(STATUS, 0) = 1
              AND UPPER(TRIM(COALESCE(KODE_KARYAWAN, ''))) = UPPER(@Kd)
            ORDER BY TGL_MASUK DESC, JAM_MASUK DESC
            """, new { Kd = kdKar });
        return Ok(ApiResponse<object?>.Ok(active));
    }

    [HttpGet("deposits/{notrans}/receipt-payload")]
    public async Task<IActionResult> GetSetoranReceiptPayload(string notrans)
    {
        string no = notrans.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var store = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                TRIM(COALESCE(NAMA_PERUSAHAAN, '')) AS NAMA_PERUSAHAAN,
                TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                TRIM(COALESCE(TELP, '')) AS TELP
            FROM SETING
            """);
        var shift = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM SETORAN_KASIR WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)",
            new { No = no });
        if (shift is null) return NotFound(ApiResponse<object>.Fail($"Setoran kasir '{no}' tidak ditemukan."));

        string realNo = Convert.ToString(shift.NOTRANS)?.Trim() ?? no;
        var tunaiRows = await conn.QueryAsync("""
            SELECT TNO, NOMINAL, JML, SUBTOTAL, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM SETORAN_KASIR_DETIL
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND UPPER(TRIM(COALESCE(JENIS, 'TUNAI'))) <> 'KELUAR'
            ORDER BY NOMINAL DESC
            """, new { No = realNo });
        var keluarRows = await conn.QueryAsync("""
            SELECT TNO, NOMINAL, JML, SUBTOTAL, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM SETORAN_KASIR_DETIL
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND UPPER(TRIM(COALESCE(JENIS, ''))) = 'KELUAR'
            ORDER BY NOMINAL DESC
            """, new { No = realNo });

        var agg = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_TRANS,
                COALESCE(SUM(TOTAL_KREDIT), 0) AS TOTAL_KREDIT,
                COALESCE(SUM(NILAI_VOUCHER), 0) AS TOTAL_VOUCHER,
                COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('KARTU KREDIT', 'KREDIT') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_KARTU_KREDIT,
                COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', 'QRIS') OR UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_DEBET,
                COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND (UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' OR UPPER(TRIM(COALESCE(JNS_KARTU, ''))) = 'QRIS') THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_QRIS,
                COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', '') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_EDC_DEBET,
                COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS TOTAL_ADMIN_KARTU,
                COALESCE(SUM(NILAI_POIN), 0) AS TOTAL_POIN
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(KODE_SETORAN)) = UPPER(@No) AND COALESCE(TRIM(NOREF), '') = ''
            """, new { No = realNo });
        var totalRetur = await conn.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(r.JML_BAYAR), 0)
            FROM TRANS_JUAL r
            JOIN TRANS_JUAL s ON UPPER(TRIM(r.NOREF)) = UPPER(TRIM(s.NOTRANS))
            WHERE UPPER(TRIM(s.KODE_SETORAN)) = UPPER(@No) AND r.NOREF IS NOT NULL AND TRIM(r.NOREF) <> ''
            """, new { No = realNo });

        var bankRates = new Dictionary<string, (string Nama, decimal Rate)>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in await conn.QueryAsync<dynamic>("SELECT TRIM(KODE_BANK) AS KODE, TRIM(NAMA_BANK) AS NAMA, COALESCE(BIAYA_ADMIN, 0) AS BIAYA_ADMIN FROM BANK"))
        {
            string bk = Convert.ToString(b.KODE)?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(bk))
                bankRates[bk] = (Convert.ToString(b.NAMA)?.Trim() ?? bk, Convert.ToDecimal(b.BIAYA_ADMIN));
        }

        var cardRaw = await conn.QueryAsync<dynamic>("""
            SELECT
                TRIM(COALESCE(KODE_BANK, '')) AS KODE_BANK,
                TRIM(COALESCE(JNS_KARTU, '')) AS JNS_KARTU,
                COUNT(*) AS JML_TX,
                COALESCE(SUM(COALESCE(NILAI_KARTU, 0)), 0) AS TOTAL_NILAI,
                COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS TOTAL_ADMIN,
                COALESCE(AVG(NULLIF(ADMIN_KARTU_PERSEN, 0)), 0) AS AVG_ADMIN_PCT
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(KODE_SETORAN)) = UPPER(@No)
              AND COALESCE(TRIM(NOREF), '') = ''
              AND COALESCE(NILAI_KARTU, 0) > 0
            GROUP BY 1, 2
            """, new { No = realNo });

        var cardBreakdown = new List<object>();
        decimal estMdrTotal = 0m;
        foreach (var c in cardRaw)
        {
            string kb = Convert.ToString(c.KODE_BANK)?.Trim() ?? string.Empty;
            string jk = Convert.ToString(c.JNS_KARTU)?.Trim() ?? string.Empty;
            string jenis = string.Equals(kb, "QRIS", StringComparison.OrdinalIgnoreCase) || string.Equals(jk, "QRIS", StringComparison.OrdinalIgnoreCase)
                ? "QRIS"
                : (string.IsNullOrEmpty(jk) ? "Debet" : jk);
            string namaBank = bankRates.TryGetValue(kb, out var br) && !string.IsNullOrWhiteSpace(br.Nama) ? br.Nama : (string.IsNullOrEmpty(kb) ? "Lainnya" : kb);
            decimal rate = bankRates.TryGetValue(kb, out var br2) && br2.Rate > 0m ? br2.Rate : Convert.ToDecimal(c.AVG_ADMIN_PCT);
            decimal totNilai = Convert.ToDecimal(c.TOTAL_NILAI);
            decimal totAdmin = Convert.ToDecimal(c.TOTAL_ADMIN);
            decimal estMdr = Math.Round(totNilai * rate / 100m, 0, MidpointRounding.AwayFromZero);
            estMdrTotal += estMdr;

            cardBreakdown.Add(new
            {
                KodeBank = string.IsNullOrEmpty(kb) ? "-" : kb,
                NamaBank = namaBank,
                JenisKartu = jenis,
                JmlTransaksi = Convert.ToInt32(c.JML_TX),
                TotalNilai = totNilai,
                TotalAdmin = totAdmin,
                TarifMdr = rate,
                EstMdr = estMdr,
                EstMasukBank = Math.Max(0m, totNilai - estMdr)
            });
        }

        int settledCount = await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*)
            FROM PETTY_CASH
            WHERE UPPER(TRIM(KELOMPOK)) = 'BANK'
              AND UPPER(TRIM(NOINVOICE)) = UPPER(@No)
              AND UPPER(TRIM(COALESCE(JENIS_BIAYA, ''))) LIKE '%SETTLEMENT%'
            """, new { No = realNo });

        decimal totalKartuKredit = Convert.ToDecimal(agg.TOTAL_KARTU_KREDIT);
        decimal totalDebet = Convert.ToDecimal(agg.TOTAL_DEBET);
        decimal totalNonTunaiKartu = totalKartuKredit + totalDebet;

        return Ok(ApiResponse<object>.Ok(new
        {
            Store = store,
            Shift = shift,
            TunaiDenominations = tunaiRows,
            KeluarExpenses = keluarRows,
            CardBreakdown = cardBreakdown,
            Summary = new
            {
                TotalTrans = Convert.ToDecimal(agg.TOTAL_TRANS),
                TotalRetur = totalRetur,
                TotalKredit = Convert.ToDecimal(agg.TOTAL_KREDIT),
                TotalVoucher = Convert.ToDecimal(agg.TOTAL_VOUCHER),
                TotalKartuKredit = totalKartuKredit,
                TotalDebet = totalDebet,
                TotalQris = Convert.ToDecimal(agg.TOTAL_QRIS),
                TotalEdcDebet = Convert.ToDecimal(agg.TOTAL_EDC_DEBET),
                TotalAdminKartu = Convert.ToDecimal(agg.TOTAL_ADMIN_KARTU),
                EstMdrTotal = estMdrTotal,
                EstMasukBank = Math.Max(0m, totalNonTunaiKartu - estMdrTotal),
                IsBankSettled = settledCount > 0,
                TotalPoin = Convert.ToDecimal(agg.TOTAL_POIN)
            }
        }));
    }

    [HttpGet("deposits/{notrans}/pdf")]
    public async Task<IActionResult> GetSetoranPdf(string notrans)
    {
        string no = notrans.Trim();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var storeRow = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                TRIM(COALESCE(NAMA_PERUSAHAAN, '')) AS NAMA_PERUSAHAAN,
                TRIM(COALESCE(ALAMAT, '')) AS ALAMAT,
                TRIM(COALESCE(TELP, '')) AS TELP
            FROM SETING
            """);
        var shift = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM SETORAN_KASIR WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)",
            new { No = no });
        if (shift is null) return NotFound(ApiResponse<object>.Fail($"Setoran kasir '{no}' tidak ditemukan."));

        string realNo = Convert.ToString(shift.NOTRANS)?.Trim() ?? no;
        var tunai = (await conn.QueryAsync<dynamic>("""
            SELECT NOMINAL, JML, SUBTOTAL, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM SETORAN_KASIR_DETIL
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND UPPER(TRIM(COALESCE(JENIS, 'TUNAI'))) <> 'KELUAR'
            ORDER BY NOMINAL DESC
            """, new { No = realNo }))
            .Select(r => new DepositDenomRow(Convert.ToDecimal(r.NOMINAL ?? 0), Convert.ToInt32(r.JML ?? 0), Convert.ToDecimal(r.SUBTOTAL ?? 0), Convert.ToString(r.KETERANGAN)?.Trim() ?? ""))
            .ToList();
        var keluar = (await conn.QueryAsync<dynamic>("""
            SELECT NOMINAL, JML, SUBTOTAL, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM SETORAN_KASIR_DETIL
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND UPPER(TRIM(COALESCE(JENIS, ''))) = 'KELUAR'
            ORDER BY NOMINAL DESC
            """, new { No = realNo }))
            .Select(r => new DepositDenomRow(Convert.ToDecimal(r.NOMINAL ?? 0), Convert.ToInt32(r.JML ?? 0), Convert.ToDecimal(r.SUBTOTAL ?? 0), Convert.ToString(r.KETERANGAN)?.Trim() ?? ""))
            .ToList();

        var agg = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_TRANS,
                COALESCE(SUM(TOTAL_KREDIT), 0) AS TOTAL_KREDIT,
                COALESCE(SUM(NILAI_VOUCHER), 0) AS TOTAL_VOUCHER,
                COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('KARTU KREDIT', 'KREDIT') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_KARTU_KREDIT,
                COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', 'QRIS') OR UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_DEBET,
                COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND (UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' OR UPPER(TRIM(COALESCE(JNS_KARTU, ''))) = 'QRIS') THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_QRIS,
                COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS TOTAL_ADMIN_KARTU,
                COALESCE(SUM(NILAI_POIN), 0) AS TOTAL_POIN
            FROM TRANS_JUAL
            WHERE UPPER(TRIM(KODE_SETORAN)) = UPPER(@No) AND COALESCE(TRIM(NOREF), '') = ''
            """, new { No = realNo });
        var totalRetur = await conn.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(r.JML_BAYAR), 0)
            FROM TRANS_JUAL r
            JOIN TRANS_JUAL s ON UPPER(TRIM(r.NOREF)) = UPPER(TRIM(s.NOTRANS))
            WHERE UPPER(TRIM(s.KODE_SETORAN)) = UPPER(@No) AND r.NOREF IS NOT NULL AND TRIM(r.NOREF) <> ''
            """, new { No = realNo });

        decimal saldoAwal = shift.SALDO_AWAL is null or DBNull ? 0m : Convert.ToDecimal(shift.SALDO_AWAL);
        decimal totalTrans = Convert.ToDecimal(agg.TOTAL_TRANS);
        decimal totalKredit = Convert.ToDecimal(agg.TOTAL_KREDIT);
        decimal totalVoucher = Convert.ToDecimal(agg.TOTAL_VOUCHER);
        decimal totalKK = Convert.ToDecimal(agg.TOTAL_KARTU_KREDIT);
        decimal totalDebet = Convert.ToDecimal(agg.TOTAL_DEBET);
        decimal totalQris = Convert.ToDecimal(agg.TOTAL_QRIS);
        decimal totalAdminKartu = Convert.ToDecimal(agg.TOTAL_ADMIN_KARTU);
        decimal totalPoin = Convert.ToDecimal(agg.TOTAL_POIN);
        decimal totalTunaiFisik = tunai.Sum(x => x.Subtotal);
        decimal totalPengeluaran = keluar.Sum(x => x.Subtotal);
        // Rumus Tunggal: Target Kas Laci = Saldo Awal + Penjualan Tunai Sistem - Pengeluaran Kasir
        decimal expectedTunai = (totalTrans - totalKredit - totalVoucher - totalKK - totalDebet - totalPoin) - totalRetur;
        decimal expectedDrawer = saldoAwal + expectedTunai - totalPengeluaran;
        decimal selisih = totalTunaiFisik - expectedDrawer;

        var model = new CashierDepositPdfModel(
            new DocStoreInfo(
                Convert.ToString(storeRow?.NAMA_PERUSAHAAN)?.Trim() ?? "TOKO",
                Convert.ToString(storeRow?.ALAMAT)?.Trim() ?? "",
                Convert.ToString(storeRow?.TELP)?.Trim() ?? ""),
            realNo,
            Convert.ToString(shift.KODE_KARYAWAN)?.Trim() ?? "-",
            shift.TGL_KELUAR is not null and not DBNull
                ? Convert.ToDateTime(shift.TGL_KELUAR).ToString("dd/MM/yyyy")
                : (shift.TGL_MASUK is not null and not DBNull ? Convert.ToDateTime(shift.TGL_MASUK).ToString("dd/MM/yyyy") : DateTime.Today.ToString("dd/MM/yyyy")),
            saldoAwal, totalTrans, totalRetur, totalTunaiFisik, totalPengeluaran, expectedDrawer, selisih,
            totalKredit, totalVoucher, totalKK, totalDebet, totalPoin,
            Convert.ToString(shift.CATATAN)?.Trim() ?? "",
            tunai, keluar,
            totalAdminKartu, totalQris);

        QuestPDF.Settings.License = LicenseType.Community;
        var bytes = new CashierDepositPdfDocument(model).GeneratePdf();
        return File(bytes, "application/pdf", $"setoran_{realNo}.pdf");
    }

    [HttpPost("deposits/open")]
    public async Task<IActionResult> OpenSetoranShift([FromBody] OpenShiftRequest req)
    {
        if (req.SaldoAwal < 0m)
            return BadRequest(ApiResponse<object>.Fail("Saldo awal shift tidak boleh negatif."));

        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        string datePart = DateTime.Now.ToString("yyMMdd");

        try
        {
            var notrans = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var existingOpen = await conn.ExecuteScalarAsync<string?>("""
                    SELECT FIRST 1 TRIM(NOTRANS)
                    FROM SETORAN_KASIR
                    WHERE COALESCE(STATUS, 0) = 1
                      AND UPPER(TRIM(COALESCE(KODE_KARYAWAN, ''))) = UPPER(@Kd)
                    """, new { Kd = kdKar }, tx);
                if (!string.IsNullOrWhiteSpace(existingOpen))
                    throw new InvalidOperationException($"Shift '{existingOpen}' masih terbuka untuk kasir ini. Tutup shift terlebih dahulu sebelum membuka shift baru.");

                var lastNo = await conn.ExecuteScalarAsync<string?>(
                    "SELECT FIRST 1 TRIM(NOTRANS) FROM SETORAN_KASIR WHERE SUBSTRING(NOTRANS FROM 3 FOR 6) = @Dp ORDER BY NOTRANS DESC",
                    new { Dp = datePart }, tx);
                int seq = 1;
                if (!string.IsNullOrWhiteSpace(lastNo) && lastNo.Length >= 13 && int.TryParse(lastNo[^5..], out int parsed))
                    seq = parsed + 1;
                string no = $"SK{datePart}{seq:D5}";

                await conn.ExecuteAsync("""
                    INSERT INTO SETORAN_KASIR (NOTRANS, KODE_KARYAWAN, TGL_MASUK, JAM_MASUK, SALDO_AWAL, CATATAN, STATUS)
                    VALUES (@No, @Kd, CURRENT_DATE, CURRENT_TIME, @Awal, @Cat, 1)
                    """, new { No = no, Kd = kdKar, Awal = req.SaldoAwal, Cat = (req.Keterangan ?? string.Empty).Trim() }, tx);

                await UserLogService.WriteAsync(conn, tx, kdKar, no,
                    $"Buka Shift Kasir {no} (Modal Awal Rp {req.SaldoAwal:N0})", "INSERT");
                return no;
            });

            return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, Status = 1, SaldoAwal = req.SaldoAwal }));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(ApiResponse<object>.Fail(ex.Message));
        }
    }

    /// <summary>
    /// Murni read-only: menghitung ringkasan transaksi shift tanpa melakukan UPDATE di HTTP GET.
    /// Tagging KODE_SETORAN dilakukan atomik saat shift ditutup pada POST /api/cash/deposits.
    /// </summary>
    [HttpGet("deposits/{notrans}/summary")]
    public async Task<IActionResult> GetSetoranSummary(string notrans)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        string no = notrans.Trim();

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var shift = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 * FROM SETORAN_KASIR WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)",
            new { No = no });
        if (shift is null)
            return NotFound(ApiResponse<object>.Fail($"Shift setoran '{no}' tidak ditemukan."));

        string realNo = Convert.ToString(shift.NOTRANS)?.Trim() ?? no;
        string kar = Convert.ToString(shift.KODE_KARYAWAN)?.Trim() ?? kdKar;
        DateTime tglMasuk = shift.TGL_MASUK is null or DBNull ? DateTime.Today : Convert.ToDateTime(shift.TGL_MASUK).Date;
        bool isOpen = Convert.ToInt32(shift.STATUS ?? 0) == 1;

        var agg = await conn.QueryFirstAsync<dynamic>(isOpen
            ? """
              SELECT
                  COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_TRANS,
                  COALESCE(SUM(POTONGAN), 0) AS TOTAL_POTONGAN,
                  COALESCE(SUM(BIAYA_LAIN), 0) AS TOTAL_BIAYA,
                  COALESCE(SUM(TOTAL_KREDIT), 0) AS TOTAL_KREDIT,
                  COALESCE(SUM(NILAI_VOUCHER), 0) AS TOTAL_VOUCHER,
                  COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('KARTU KREDIT', 'KREDIT') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_KARTU_KREDIT,
                  COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', 'QRIS') OR UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_DEBET,
                  COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND (UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' OR UPPER(TRIM(COALESCE(JNS_KARTU, ''))) = 'QRIS') THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_QRIS,
                  COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', '') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_EDC_DEBET,
                  COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS TOTAL_ADMIN_KARTU,
                  COALESCE(SUM(NILAI_POIN), 0) AS TOTAL_POIN
              FROM TRANS_JUAL
              WHERE TGL_TRANS >= @Tgl
                AND COALESCE(TRIM(NOREF), '') = ''
                AND (UPPER(TRIM(COALESCE(KODE_SETORAN, ''))) = UPPER(@No)
                     OR (COALESCE(TRIM(KODE_SETORAN), '') = '' AND UPPER(TRIM(COALESCE(KODE_KARYAWAN, ''))) = UPPER(@Kar)))
              """
            : """
              SELECT
                  COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_TRANS,
                  COALESCE(SUM(POTONGAN), 0) AS TOTAL_POTONGAN,
                  COALESCE(SUM(BIAYA_LAIN), 0) AS TOTAL_BIAYA,
                  COALESCE(SUM(TOTAL_KREDIT), 0) AS TOTAL_KREDIT,
                  COALESCE(SUM(NILAI_VOUCHER), 0) AS TOTAL_VOUCHER,
                  COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('KARTU KREDIT', 'KREDIT') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_KARTU_KREDIT,
                  COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', 'QRIS') OR UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_DEBET,
                  COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND (UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' OR UPPER(TRIM(COALESCE(JNS_KARTU, ''))) = 'QRIS') THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_QRIS,
                  COALESCE(SUM(CASE WHEN COALESCE(NILAI_KARTU, 0) > 0 AND UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', '') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_EDC_DEBET,
                  COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS TOTAL_ADMIN_KARTU,
                  COALESCE(SUM(NILAI_POIN), 0) AS TOTAL_POIN
              FROM TRANS_JUAL
              WHERE UPPER(TRIM(COALESCE(KODE_SETORAN, ''))) = UPPER(@No)
                AND COALESCE(TRIM(NOREF), '') = ''
              """, new { No = realNo, Kar = kar, Tgl = tglMasuk });

        var totalRetur = await conn.ExecuteScalarAsync<decimal>(isOpen
            ? """
              SELECT COALESCE(SUM(r.JML_BAYAR), 0)
              FROM TRANS_JUAL r
              JOIN TRANS_JUAL s ON UPPER(TRIM(r.NOREF)) = UPPER(TRIM(s.NOTRANS))
              WHERE r.TGL_TRANS >= @Tgl AND s.TGL_TRANS >= @Tgl
                AND r.NOREF IS NOT NULL AND TRIM(r.NOREF) <> ''
                AND (UPPER(TRIM(COALESCE(s.KODE_SETORAN, ''))) = UPPER(@No)
                     OR (COALESCE(TRIM(s.KODE_SETORAN), '') = '' AND UPPER(TRIM(COALESCE(s.KODE_KARYAWAN, ''))) = UPPER(@Kar)))
              """
            : """
              SELECT COALESCE(SUM(r.JML_BAYAR), 0)
              FROM TRANS_JUAL r
              JOIN TRANS_JUAL s ON UPPER(TRIM(r.NOREF)) = UPPER(TRIM(s.NOTRANS))
              WHERE UPPER(TRIM(COALESCE(s.KODE_SETORAN, ''))) = UPPER(@No)
                AND r.NOREF IS NOT NULL AND TRIM(r.NOREF) <> ''
              """, new { No = realNo, Kar = kar, Tgl = tglMasuk });

        var totalKeluar = await conn.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(SUBTOTAL), 0)
            FROM SETORAN_KASIR_DETIL
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND UPPER(TRIM(COALESCE(JENIS, ''))) = 'KELUAR'
            """, new { No = realNo });

        decimal saldoAwal = Convert.ToDecimal(shift.SALDO_AWAL ?? 0m);
        decimal totalBrg = Convert.ToDecimal(agg.TOTAL_TRANS);
        decimal totalKredit = Convert.ToDecimal(agg.TOTAL_KREDIT);
        decimal totalVoucher = Convert.ToDecimal(agg.TOTAL_VOUCHER);
        decimal totalKK = Convert.ToDecimal(agg.TOTAL_KARTU_KREDIT);
        decimal totalDebet = Convert.ToDecimal(agg.TOTAL_DEBET);
        decimal totalPoin = Convert.ToDecimal(agg.TOTAL_POIN);
        decimal expectedTunai = totalBrg - totalRetur - totalKredit - totalVoucher - totalKK - totalDebet - totalPoin;

        return Ok(ApiResponse<object>.Ok(new
        {
            Notrans = realNo,
            KodeKaryawan = kar,
            SaldoAwal = saldoAwal,
            TotalTrans = totalBrg,
            TotalRetur = totalRetur,
            TotalPotongan = Convert.ToDecimal(agg.TOTAL_POTONGAN),
            TotalBiaya = Convert.ToDecimal(agg.TOTAL_BIAYA),
            TotalKredit = totalKredit,
            TotalVoucher = totalVoucher,
            TotalKartuKredit = totalKK,
            TotalDebet = totalDebet,
            TotalQris = Convert.ToDecimal(agg.TOTAL_QRIS),
            TotalEdcDebet = Convert.ToDecimal(agg.TOTAL_EDC_DEBET),
            TotalAdminKartu = Convert.ToDecimal(agg.TOTAL_ADMIN_KARTU),
            TotalPoin = totalPoin,
            TotalKeluar = totalKeluar,
            ExpectedTunai = expectedTunai,
            ExpectedDrawer = saldoAwal + expectedTunai - totalKeluar
        }));
    }

    [HttpPost("deposits")]
    public async Task<IActionResult> CreateSetoranKasir([FromBody] SetoranKasirRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        bool isClosingExisting = !string.IsNullOrWhiteSpace(req.Notrans);
        string notrans = isClosingExisting ? req.Notrans!.Trim() : $"SK{DateTime.Now:yyMMddHHmmss}";

        // Rumus Tunggal Setoran Kasir:
        // Target Kas Laci = Saldo Awal + Penjualan Tunai Sistem - Pengeluaran Kasir
        // JML_SETOR       = Total Pecahan Fisik (+ Tambahan Tunai)
        // SELISIH         = JML_SETOR - Target Kas Laci
        decimal totalKeluar = req.Denominations
            .Where(d => d.Jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase))
            .Sum(d => d.Nominal * d.Jml);
        decimal totalFisik = req.Denominations
            .Where(d => !d.Jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase))
            .Sum(d => d.Nominal * d.Jml);
        decimal effectiveSetor = totalFisik > 0m ? totalFisik : req.JmlSetor;
        decimal targetLaci = req.SaldoAwal + req.JmlTransTunai - totalKeluar;
        decimal selisih = effectiveSetor - targetLaci;

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (isClosingExisting)
            {
                var shift = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 KODE_KARYAWAN, TGL_MASUK FROM SETORAN_KASIR WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)",
                    new { No = notrans }, tx);
                string kar = Convert.ToString(shift?.KODE_KARYAWAN)?.Trim() ?? kdKar;
                DateTime tglMasuk = shift?.TGL_MASUK is null or DBNull ? DateTime.Today : Convert.ToDateTime(shift!.TGL_MASUK).Date;

                await conn.ExecuteAsync("""
                    UPDATE TRANS_JUAL SET KODE_SETORAN = @No
                    WHERE TGL_TRANS >= @Tgl
                      AND (KODE_SETORAN IS NULL OR TRIM(KODE_SETORAN) = '')
                      AND UPPER(TRIM(COALESCE(KODE_KARYAWAN, ''))) = UPPER(@Kar)
                    """, new { No = notrans, Kar = kar, Tgl = tglMasuk }, tx);

                await conn.ExecuteAsync("""
                    UPDATE SETORAN_KASIR
                    SET TGL_KELUAR = CURRENT_DATE,
                        JAM_KELUAR = CURRENT_TIME,
                        JML_SETOR = @Setor,
                        JML_TRANS_TUNAI = @Tunai,
                        SELISIH = @Sel,
                        CATATAN = @Cat,
                        STATUS = 0
                    WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)
                    """, new { No = notrans, Setor = effectiveSetor, Tunai = req.JmlTransTunai, Sel = selisih, Cat = req.Catatan ?? "" }, tx);
                await conn.ExecuteAsync("DELETE FROM SETORAN_KASIR_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)", new { No = notrans }, tx);
            }
            else
            {
                await conn.ExecuteAsync("""
                    INSERT INTO SETORAN_KASIR (NOTRANS, KODE_KARYAWAN, TGL_MASUK, TGL_KELUAR, JAM_MASUK, JAM_KELUAR, SALDO_AWAL, JML_SETOR, JML_TRANS_TUNAI, SELISIH, CATATAN, STATUS)
                    VALUES (@No, @Kd, CURRENT_DATE, CURRENT_DATE, CURRENT_TIME, CURRENT_TIME, @Awal, @Setor, @Tunai, @Sel, @Cat, 0)
                    """, new { No = notrans, Kd = kdKar, Awal = req.SaldoAwal, Setor = effectiveSetor, Tunai = req.JmlTransTunai, Sel = selisih, Cat = req.Catatan ?? "" }, tx);
            }

            int tno = 1;
            foreach (var d in req.Denominations)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO SETORAN_KASIR_DETIL (NOTRANS, TNO, JENIS, NOMINAL, JML, SUBTOTAL, KETERANGAN)
                    VALUES (@No, @Tno, @Jns, @Nom, @Jml, @Sub, @Ket)
                    """, new
                {
                    No = notrans,
                    Tno = tno++,
                    Jns = d.Jenis,
                    Nom = d.Nominal,
                    Jml = d.Jml,
                    Sub = d.Nominal * d.Jml,
                    Ket = d.Keterangan ?? ""
                }, tx);
            }

            await UserLogService.WriteAsync(conn, tx, kdKar, notrans,
                $"Tutup Setoran Kasir {notrans} · Fisik Rp {effectiveSetor:N0} · Selisih Rp {selisih:N0}", "UPDATE");
        });

        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, JmlSetor = effectiveSetor, TargetLaci = targetLaci, Selisih = selisih, Status = 0 }));
    }

    /// <summary>
    /// Posting settlement non-tunai (QRIS/EDC/Kartu) dari shift setoran ke Buku Bank (PETTY_CASH)
    /// secara atomik memakai Metode Bruto + Beban MDR (tanpa double-counting omzet barang di Laba Bersih):
    /// 1) Masuk: Pokok Belanja (JENISNERACA kosong)
    /// 2) Masuk: Admin Bank Ditagih (JENISNERACA = PENDAPATAN NON OPERASIONAL)
    /// 3) Keluar: Beban MDR Bank Aktual (JENISNERACA = BIAYA UMUM DAN ADMINISTRASI)
    /// </summary>
    [HttpPost("deposits/{notrans}/settle-bank")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> SettleDepositBank(string notrans, [FromBody] SettleDepositBankRequest req)
    {
        string no = notrans.Trim();
        string bankGroup = string.IsNullOrWhiteSpace(req.BankGroup) ? "Bank" : req.BankGroup.Trim();
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";

        try
        {
            var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var shift = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 NOTRANS, TGL_KELUAR, TGL_MASUK FROM SETORAN_KASIR WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)",
                    new { No = no }, tx)
                    ?? throw new KeyNotFoundException($"Setoran kasir '{no}' tidak ditemukan.");

                string realNo = Convert.ToString(shift.NOTRANS)?.Trim() ?? no;

                int alreadySettled = await conn.ExecuteScalarAsync<int>("""
                    SELECT COUNT(*)
                    FROM PETTY_CASH
                    WHERE UPPER(TRIM(KELOMPOK)) = UPPER(@Kel)
                      AND UPPER(TRIM(NOINVOICE)) = UPPER(@No)
                      AND UPPER(TRIM(COALESCE(JENIS_BIAYA, ''))) LIKE '%SETTLEMENT%'
                    """, new { Kel = bankGroup, No = realNo }, tx);

                if (alreadySettled > 0)
                    throw new InvalidOperationException($"Settlement non-tunai untuk shift '{realNo}' sudah pernah diposting ke Buku {bankGroup}.");

                var agg = await conn.QueryFirstAsync<dynamic>("""
                    SELECT
                        COALESCE(SUM(COALESCE(NILAI_KARTU, 0)), 0) AS TOTAL_KARTU,
                        COALESCE(SUM(COALESCE(ADMIN_KARTU_NILAI, 0)), 0) AS TOTAL_ADMIN_KARTU
                    FROM TRANS_JUAL
                    WHERE UPPER(TRIM(KODE_SETORAN)) = UPPER(@No)
                      AND COALESCE(TRIM(NOREF), '') = ''
                    """, new { No = realNo }, tx);

                decimal bruto = req.TotalBruto is > 0m ? req.TotalBruto.Value : Convert.ToDecimal(agg.TOTAL_KARTU);
                decimal adminDitagih = req.TotalAdminDitagih is >= 0m ? req.TotalAdminDitagih.Value : Convert.ToDecimal(agg.TOTAL_ADMIN_KARTU);
                decimal mdrBank = req.MdrBank;

                if (bruto <= 0m)
                    throw new ArgumentException("Tidak ada nilai transaksi non-tunai (kartu/QRIS) yang dapat diposting untuk shift ini.");
                if (adminDitagih < 0m || adminDitagih > bruto)
                    throw new ArgumentException("Admin bank ditagih harus berada di antara 0 dan total bruto non-tunai.");
                if (mdrBank < 0m || mdrBank >= bruto)
                    throw new ArgumentException("Potongan MDR bank harus >= 0 dan lebih kecil dari total bruto non-tunai.");

                decimal pokok = bruto - adminDitagih;
                DateTime tgl = req.TglSettlement?.Date ?? DateTime.Today;
                string extraNote = string.IsNullOrWhiteSpace(req.Catatan) ? string.Empty : $" ({req.Catatan.Trim()})";
                int entriesCreated = 0;

                if (pokok > 0m)
                {
                    await PettyCashLedgerHelper.InsertEntryAsync(
                        conn, tx, bankGroup, "Masuk", pokok,
                        $"Settlement Non-Tunai Shift {realNo} (Pokok Belanja){extraNote}",
                        kdKar, nmKar, tgl,
                        noInvoice: realNo,
                        jenisBiaya: "Settlement Non-Tunai",
                        jenisNeraca: "");
                    entriesCreated++;
                }

                if (adminDitagih > 0m)
                {
                    await PettyCashLedgerHelper.InsertEntryAsync(
                        conn, tx, bankGroup, "Masuk", adminDitagih,
                        $"Pendapatan Admin Bank Shift {realNo}{extraNote}",
                        kdKar, nmKar, tgl,
                        noInvoice: realNo,
                        jenisBiaya: "Pendapatan Admin Bank",
                        jenisNeraca: "PENDAPATAN NON OPERASIONAL");
                    entriesCreated++;
                }

                if (mdrBank > 0m)
                {
                    await PettyCashLedgerHelper.InsertEntryAsync(
                        conn, tx, bankGroup, "Keluar", mdrBank,
                        $"Beban MDR / Admin Bank Shift {realNo}{extraNote}",
                        kdKar, nmKar, tgl,
                        noInvoice: realNo,
                        jenisBiaya: "Biaya Admin / MDR Bank",
                        jenisNeraca: "BIAYA UMUM DAN ADMINISTRASI");
                    entriesCreated++;
                }

                await UserLogService.WriteAsync(conn, tx, kdKar, realNo,
                    $"Posting Settlement Non-Tunai {realNo} ke Buku {bankGroup} · Bruto Rp {bruto:N0} · Admin Rp {adminDitagih:N0} · MDR Rp {mdrBank:N0} · Neto Rp {bruto - mdrBank:N0}",
                    "INSERT");

                return new
                {
                    Notrans = realNo,
                    Kelompok = bankGroup,
                    Bruto = bruto,
                    Pokok = pokok,
                    AdminDitagih = adminDitagih,
                    MdrBank = mdrBank,
                    NetoMasukBank = bruto - mdrBank,
                    SurplusAdmin = adminDitagih - mdrBank,
                    EntriesCreated = entriesCreated
                };
            });

            MasterCatalogService.InvalidateGlobal();
            return Ok(ApiResponse<object>.Ok(result));
        }
        catch (KeyNotFoundException ex) { return NotFound(ApiResponse<object>.Fail(ex.Message)); }
        catch (InvalidOperationException ex) { return Conflict(ApiResponse<object>.Fail(ex.Message)); }
        catch (ArgumentException ex) { return BadRequest(ApiResponse<object>.Fail(ex.Message)); }
    }
}

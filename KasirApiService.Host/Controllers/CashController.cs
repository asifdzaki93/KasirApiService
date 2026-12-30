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
    private readonly IFirebirdDbFactory _db;
    private readonly ReportService _reports;

    public CashController(IFirebirdDbFactory db, ReportService reports)
    {
        _db = db;
        _reports = reports;
    }

    [HttpGet("petty-cash/{kelompok}")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> GetPettyCash(string kelompok) =>
        Ok(ApiResponse<object>.Ok(await _reports.GetPettyCashWithRunningBalanceAsync(kelompok)));

    [HttpPost("petty-cash")]
    [RequireMenu("MN0021")]
    public async Task<IActionResult> AddPettyCash([FromBody] PettyCashRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";

        var notrans = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var prefikRaw1 = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_PETTY) FROM SETING", transaction: tx);
            var prefik = string.IsNullOrWhiteSpace(prefikRaw1) ? "PC" : prefikRaw1.Trim();
            var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PETTY_CASH_ID, 1) FROM RDB$DATABASE", transaction: tx);
            var no = $"{prefik}{DateTime.Now:yyMMdd}{tid:D6}";
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            decimal masuk = req.Jenis.Equals("Masuk", StringComparison.OrdinalIgnoreCase) ? req.Nominal : 0m;
            decimal keluar = req.Jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase) ? req.Nominal : 0m;

            await conn.ExecuteAsync("""
                INSERT INTO PETTY_CASH (NOTRANS, KODE, KELOMPOK, TGL_INPUT, NOINVOICE, JENIS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KAS_MASUK, KAS_KELUAR, JENIS_BIAYA, TGL, PERIODE)
                VALUES (@No, @Kode, @Kel, CURRENT_DATE, @Inv, @Jns, @KdKar, @NmKar, @Ket, @Masuk, @Keluar, @JnsBiaya, CURRENT_DATE, @Periode)
                """, new { No = no, Kode = prefik, Kel = req.Kelompok, Inv = req.NoInvoice ?? no, Jns = req.Jenis, KdKar = kdKar, NmKar = nmKar, Ket = req.Keterangan, Masuk = masuk, Keluar = keluar, JnsBiaya = req.JenisBiaya ?? "", Periode = periode }, tx);

            return no;
        });

        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans }));
    }

    [HttpPost("transfers")]
    [RequireMenu("MN0024")]
    public async Task<IActionResult> TransferCash([FromQuery] string fromKelompok, [FromQuery] string toKelompok, [FromQuery] decimal nominal, [FromQuery] string? keterangan = null)
    {
        if (nominal <= 0) return BadRequest(ApiResponse<object>.Fail("Nominal harus > 0."));
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        var nmKar = User.FindFirstValue(ClaimTypes.Name) ?? "admin";

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var prefikRaw2 = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_PETTY) FROM SETING", transaction: tx);
            var prefik = string.IsNullOrWhiteSpace(prefikRaw2) ? "PC" : prefikRaw2.Trim();
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            var noOut = $"{prefik}M1{DateTime.Now:yyMMddHHmmss}";
            var noIn = $"{prefik}M2{DateTime.Now:yyMMddHHmmss}";
            string ket = string.IsNullOrWhiteSpace(keterangan) ? $"Mutasi Kas {fromKelompok} -> {toKelompok}" : keterangan;

            await conn.ExecuteAsync("""
                INSERT INTO PETTY_CASH (NOTRANS, KODE, KELOMPOK, TGL_INPUT, JENIS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KAS_MASUK, KAS_KELUAR, TGL, PERIODE)
                VALUES (@No, @Kd, @Kel, CURRENT_DATE, 'Keluar', @KdKar, @NmKar, @Ket, 0, @Nom, CURRENT_DATE, @Per)
                """, new { No = noOut, Kd = prefik, Kel = fromKelompok, KdKar = kdKar, NmKar = nmKar, Ket = ket, Nom = nominal, Per = periode }, tx);

            await conn.ExecuteAsync("""
                INSERT INTO PETTY_CASH (NOTRANS, KODE, KELOMPOK, TGL_INPUT, JENIS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KAS_MASUK, KAS_KELUAR, TGL, PERIODE)
                VALUES (@No, @Kd, @Kel, CURRENT_DATE, 'Masuk', @KdKar, @NmKar, @Ket, @Nom, 0, CURRENT_DATE, @Per)
                """, new { No = noIn, Kd = prefik, Kel = toKelompok, KdKar = kdKar, NmKar = nmKar, Ket = ket, Nom = nominal, Per = periode }, tx);
        });

        return Ok(ApiResponse<object>.Ok(new { Transferred = nominal, From = fromKelompok, To = toKelompok }));
    }

    [HttpGet("deposits")]
    public async Task<IActionResult> GetSetoranKasir()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT FIRST 50 * FROM SETORAN_KASIR ORDER BY TGL_MASUK DESC")));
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
            "SELECT FIRST 1 * FROM SETORAN_KASIR WHERE TRIM(NOTRANS) = @No",
            new { No = no });
        if (shift is null) return NotFound(ApiResponse<object>.Fail($"Setoran kasir '{no}' tidak ditemukan."));

        var tunaiRows = await conn.QueryAsync("""
            SELECT TNO, NOMINAL, JML, SUBTOTAL, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM SETORAN_KASIR_DETIL
            WHERE TRIM(NOTRANS) = @No AND UPPER(TRIM(COALESCE(JENIS, 'TUNAI'))) <> 'KELUAR'
            ORDER BY NOMINAL DESC
            """, new { No = no });
        var keluarRows = await conn.QueryAsync("""
            SELECT TNO, NOMINAL, JML, SUBTOTAL, TRIM(COALESCE(KETERANGAN, '')) AS KETERANGAN
            FROM SETORAN_KASIR_DETIL
            WHERE TRIM(NOTRANS) = @No AND UPPER(TRIM(COALESCE(JENIS, ''))) = 'KELUAR'
            ORDER BY NOMINAL DESC
            """, new { No = no });

        var agg = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_TRANS,
                COALESCE(SUM(TOTAL_KREDIT), 0) AS TOTAL_KREDIT,
                COALESCE(SUM(NILAI_VOUCHER), 0) AS TOTAL_VOUCHER,
                COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('KARTU KREDIT', 'KREDIT') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_KARTU_KREDIT,
                COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', 'QRIS') OR UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_DEBET,
                COALESCE(SUM(NILAI_POIN), 0) AS TOTAL_POIN
            FROM TRANS_JUAL
            WHERE TRIM(KODE_SETORAN) = @No AND COALESCE(TRIM(NOREF), '') = ''
            """, new { No = no });
        var totalRetur = await conn.ExecuteScalarAsync<decimal>("""
            SELECT COALESCE(SUM(r.JML_BAYAR), 0)
            FROM TRANS_JUAL r
            JOIN TRANS_JUAL s ON TRIM(r.NOREF) = TRIM(s.NOTRANS)
            WHERE s.KODE_SETORAN = @No AND r.NOREF IS NOT NULL AND TRIM(r.NOREF) <> ''
            """, new { No = no });

        return Ok(ApiResponse<object>.Ok(new
        {
            Store = store,
            Shift = shift,
            TunaiDenominations = tunaiRows,
            KeluarExpenses = keluarRows,
            Summary = new
            {
                TotalTrans = Convert.ToDecimal(agg.TOTAL_TRANS),
                TotalRetur = totalRetur,
                TotalKredit = Convert.ToDecimal(agg.TOTAL_KREDIT),
                TotalVoucher = Convert.ToDecimal(agg.TOTAL_VOUCHER),
                TotalKartuKredit = Convert.ToDecimal(agg.TOTAL_KARTU_KREDIT),
                TotalDebet = Convert.ToDecimal(agg.TOTAL_DEBET),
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
        decimal totalPoin = Convert.ToDecimal(agg.TOTAL_POIN);
        decimal totalTunaiFisik = tunai.Sum(x => x.Subtotal);
        decimal totalPengeluaran = keluar.Sum(x => x.Subtotal);
        decimal expected = saldoAwal + (totalTrans - totalKredit - totalVoucher - totalKK - totalDebet - totalPoin) - totalRetur;
        decimal selisih = (totalTunaiFisik + totalPengeluaran) - expected;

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
            saldoAwal, totalTrans, totalRetur, totalTunaiFisik, totalPengeluaran, expected, selisih,
            totalKredit, totalVoucher, totalKK, totalDebet, totalPoin,
            Convert.ToString(shift.CATATAN)?.Trim() ?? "",
            tunai, keluar);

        QuestPDF.Settings.License = LicenseType.Community;
        var bytes = new CashierDepositPdfDocument(model).GeneratePdf();
        return File(bytes, "application/pdf", $"setoran_{realNo}.pdf");
    }

    [HttpPost("deposits/open")]
    public async Task<IActionResult> OpenSetoranShift([FromBody] OpenShiftRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        string datePart = DateTime.Now.ToString("yyMMdd");

        var notrans = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var lastNo = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(NOTRANS) FROM SETORAN_KASIR WHERE SUBSTRING(NOTRANS FROM 3 FOR 6) = @Dp ORDER BY NOTRANS DESC",
                new { Dp = datePart }, tx);
            int seq = 1;
            if (!string.IsNullOrWhiteSpace(lastNo) && lastNo.Length >= 13 && int.TryParse(lastNo[^5..], out int parsed))
                seq = parsed + 1;
            string no = $"SK{datePart}{seq:D5}";

            // Sesuai FrmZShiftKasir: STATUS = 1 menandakan shift sedang terbuka
            await conn.ExecuteAsync("""
                INSERT INTO SETORAN_KASIR (NOTRANS, KODE_KARYAWAN, TGL_MASUK, JAM_MASUK, SALDO_AWAL, STATUS)
                VALUES (@No, @Kd, CURRENT_DATE, CURRENT_TIME, @Awal, 1)
                """, new { No = no, Kd = kdKar, Awal = req.SaldoAwal }, tx);
            return no;
        });

        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, Status = 1, SaldoAwal = req.SaldoAwal }));
    }

    [HttpGet("deposits/{notrans}/summary")]
    public async Task<IActionResult> GetSetoranSummary(string notrans)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        string no = notrans.Trim();

        var summary = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var shift = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 * FROM SETORAN_KASIR WHERE TRIM(NOTRANS) = @No",
                new { No = no }, tx)
                ?? throw new KeyNotFoundException($"Shift setoran '{no}' tidak ditemukan.");

            string kar = Convert.ToString(shift.KODE_KARYAWAN)?.Trim() ?? kdKar;
            DateTime tglMasuk = shift.TGL_MASUK is null or DBNull ? DateTime.Today : Convert.ToDateTime(shift.TGL_MASUK).Date;

            // Tag transaksi kasir sejak tanggal masuk shift (termasuk transaksi lintas tengah malam)
            await conn.ExecuteAsync("""
                UPDATE TRANS_JUAL SET KODE_SETORAN = @No
                WHERE TGL_TRANS >= @Tgl
                  AND (KODE_SETORAN IS NULL OR KODE_SETORAN = '')
                  AND UPPER(TRIM(COALESCE(KODE_KARYAWAN, ''))) = UPPER(@Kar)
                """, new { No = no, Kar = kar, Tgl = tglMasuk }, tx);

            var agg = await conn.QueryFirstAsync<dynamic>("""
                SELECT
                    COALESCE(SUM(TOTAL_TRANS), 0) AS TOTAL_TRANS,
                    COALESCE(SUM(POTONGAN), 0) AS TOTAL_POTONGAN,
                    COALESCE(SUM(BIAYA_LAIN), 0) AS TOTAL_BIAYA,
                    COALESCE(SUM(TOTAL_KREDIT), 0) AS TOTAL_KREDIT,
                    COALESCE(SUM(NILAI_VOUCHER), 0) AS TOTAL_VOUCHER,
                    COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('KARTU KREDIT', 'KREDIT') AND UPPER(TRIM(COALESCE(KODE_BANK, ''))) <> 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_KARTU_KREDIT,
                    COALESCE(SUM(CASE WHEN UPPER(TRIM(COALESCE(JNS_KARTU, ''))) IN ('DEBET', 'QRIS') OR UPPER(TRIM(COALESCE(KODE_BANK, ''))) = 'QRIS' THEN NILAI_KARTU ELSE 0 END), 0) AS TOTAL_DEBET,
                    COALESCE(SUM(NILAI_POIN), 0) AS TOTAL_POIN
                FROM TRANS_JUAL
                WHERE TGL_TRANS >= @Tgl AND TRIM(KODE_SETORAN) = @No AND COALESCE(TRIM(NOREF), '') = ''
                """, new { No = no, Tgl = tglMasuk }, tx);

            var totalRetur = await conn.ExecuteScalarAsync<decimal>("""
                SELECT COALESCE(SUM(r.JML_BAYAR), 0)
                FROM TRANS_JUAL r
                JOIN TRANS_JUAL s ON TRIM(r.NOREF) = TRIM(s.NOTRANS)
                WHERE r.TGL_TRANS >= @Tgl AND s.TGL_TRANS >= @Tgl AND TRIM(s.KODE_SETORAN) = @No
                  AND r.NOREF IS NOT NULL AND TRIM(r.NOREF) <> ''
                """, new { No = no, Tgl = tglMasuk }, tx);

            decimal saldoAwal = Convert.ToDecimal(shift.SALDO_AWAL ?? 0m);
            decimal totalBrg = Convert.ToDecimal(agg.TOTAL_TRANS);
            decimal totalKredit = Convert.ToDecimal(agg.TOTAL_KREDIT);
            decimal totalVoucher = Convert.ToDecimal(agg.TOTAL_VOUCHER);
            decimal totalKK = Convert.ToDecimal(agg.TOTAL_KARTU_KREDIT);
            decimal totalDebet = Convert.ToDecimal(agg.TOTAL_DEBET);
            decimal totalPoin = Convert.ToDecimal(agg.TOTAL_POIN);
            decimal expectedTunai = totalBrg - totalRetur - totalKredit - totalVoucher - totalKK - totalDebet - totalPoin;

            return new
            {
                Notrans = no,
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
                TotalPoin = totalPoin,
                ExpectedTunai = expectedTunai,
                ExpectedDrawer = saldoAwal + expectedTunai
            };
        });

        return Ok(ApiResponse<object>.Ok(summary));
    }

    [HttpPost("deposits")]
    public async Task<IActionResult> CreateSetoranKasir([FromBody] SetoranKasirRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        bool isClosingExisting = !string.IsNullOrWhiteSpace(req.Notrans);
        string notrans = isClosingExisting ? req.Notrans!.Trim() : $"SK{DateTime.Now:yyMMddHHmmss}";
        decimal totalKeluar = req.Denominations
            .Where(d => d.Jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase))
            .Sum(d => d.Nominal * d.Jml);
        decimal totalFisik = req.Denominations
            .Where(d => !d.Jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase))
            .Sum(d => d.Nominal * d.Jml);
        decimal effectiveSetor = totalFisik > 0m || totalKeluar > 0m ? (totalFisik + totalKeluar) : req.JmlSetor;
        decimal selisih = effectiveSetor - (req.SaldoAwal + req.JmlTransTunai);

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (isClosingExisting)
            {
                // Sesuai FrmZSetoranKasir: STATUS = 0 menandakan shift sudah ditutup/disetor (INTEGER!)
                await conn.ExecuteAsync("""
                    UPDATE SETORAN_KASIR
                    SET TGL_KELUAR = CURRENT_DATE,
                        JAM_KELUAR = CURRENT_TIME,
                        JML_SETOR = @Setor,
                        JML_TRANS_TUNAI = @Tunai,
                        SELISIH = @Sel,
                        CATATAN = @Cat,
                        STATUS = 0
                    WHERE TRIM(NOTRANS) = @No
                    """, new { No = notrans, Setor = effectiveSetor, Tunai = req.JmlTransTunai, Sel = selisih, Cat = req.Catatan ?? "" }, tx);
                await conn.ExecuteAsync("DELETE FROM SETORAN_KASIR_DETIL WHERE TRIM(NOTRANS) = @No", new { No = notrans }, tx);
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
                    """, new { No = notrans, Tno = tno++, Jns = d.Jenis, Nom = d.Nominal, Jml = d.Jml, Sub = d.Nominal * d.Jml, Ket = d.Keterangan ?? "" }, tx);
            }
        });

        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, Selisih = selisih, Status = 0 }));
    }
}

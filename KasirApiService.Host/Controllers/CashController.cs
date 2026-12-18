using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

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
            var prefik = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_PETTY) FROM SETING", transaction: tx) ?? "PC";
            var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PETTY_CASH_ID, 0) + 1 FROM RDB$DATABASE", transaction: tx);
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
            var prefik = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(PREFIK_PETTY) FROM SETING", transaction: tx) ?? "PC";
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

    [HttpGet("shifts")]
    public async Task<IActionResult> GetShifts()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT FIRST 50 * FROM SHIFT_KASIR ORDER BY TID DESC")));
    }

    [HttpPost("shifts/open")]
    public async Task<IActionResult> OpenShift([FromBody] OpenShiftRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_SHIFT_KASIR_ID, 1) FROM RDB$DATABASE");
        await conn.ExecuteAsync("""
            INSERT INTO SHIFT_KASIR (TID, KODE_KARYAWAN, TGL, JAM_MASUK, SALDO_AWAL, KETERANGAN, STATUS)
            VALUES (@Tid, @KdKar, CURRENT_DATE, CURRENT_TIME, @Saldo, @Ket, 0)
            """, new { Tid = tid, KdKar = kdKar, Saldo = req.SaldoAwal, Ket = req.Keterangan ?? "" });
        return Ok(ApiResponse<object>.Ok(new { Tid = tid, Status = 0 }));
    }

    [HttpPost("shifts/{tid}/close")]
    public async Task<IActionResult> CloseShift(long tid, [FromBody] CloseShiftRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var summary = await conn.QueryFirstAsync<dynamic>("""
            SELECT
                COALESCE(SUM(CASE WHEN CARA_BAYAR = 'Tunai' THEN TOTAL_TRANS ELSE 0 END), 0) AS TUNAI,
                COALESCE(SUM(CASE WHEN CARA_BAYAR = 'Kredit' THEN TOTAL_TRANS ELSE 0 END), 0) AS KREDIT,
                COALESCE(SUM(CASE WHEN JNS_KARTU = 'Kredit' THEN NILAI_KARTU ELSE 0 END), 0) AS KARTU_KREDIT,
                COALESCE(SUM(CASE WHEN JNS_KARTU = 'Debet' THEN NILAI_KARTU ELSE 0 END), 0) AS DEBET,
                COALESCE(SUM(NILAI_POIN), 0) AS POIN,
                COALESCE(SUM(NILAI_VOUCHER), 0) AS VOUCHER
            FROM TRANS_JUAL
            WHERE TGL_TRANS = CURRENT_DATE AND TRIM(KODE_KARYAWAN) = @KdKar
            """, new { KdKar = kdKar });

        await conn.ExecuteAsync("""
            UPDATE SHIFT_KASIR SET
                JAM_KELUAR = CURRENT_TIME,
                JML_TUNAI = @Tunai, JML_KREDIT = @Kredit, JML_KARTU_KREDIT = @KK,
                JML_DEBET = @Debet, JML_POIN = @Poin, JML_VOUCHER = @Voucher,
                TUNAI_AKTUAL = @TA, KREDIT_AKTUAL = @KA, KARTU_KREDIT_AKTUAL = @KKA,
                DEBET_AKTUAL = @DA, POIN_AKTUAL = @PA, VOUCHER_AKTUAL = @VA,
                KETERANGAN = @Ket, STATUS = 1
            WHERE TID = @Tid
            """, new
        {
            Tid = tid,
            Tunai = Convert.ToDecimal(summary.TUNAI),
            Kredit = Convert.ToDecimal(summary.KREDIT),
            KK = Convert.ToDecimal(summary.KARTU_KREDIT),
            Debet = Convert.ToDecimal(summary.DEBET),
            Poin = Convert.ToDecimal(summary.POIN),
            Voucher = Convert.ToDecimal(summary.VOUCHER),
            TA = req.TunaiAktual, KA = req.KreditAktual, KKA = req.KartuKreditAktual,
            DA = req.DebetAktual, PA = req.PoinAktual, VA = req.VoucherAktual,
            Ket = req.Keterangan ?? ""
        });

        return Ok(ApiResponse<object>.Ok(new { Tid = tid, Status = "Tutup", SystemSummary = summary }));
    }

    [HttpGet("deposits")]
    [RequireMenu("MN0101")]
    public async Task<IActionResult> GetSetoranKasir()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return Ok(ApiResponse<object>.Ok(await conn.QueryAsync("SELECT FIRST 50 * FROM SETORAN_KASIR ORDER BY TGL_MASUK DESC")));
    }

    [HttpPost("deposits")]
    [RequireMenu("MN0101")]
    public async Task<IActionResult> CreateSetoranKasir([FromBody] SetoranKasirRequest req)
    {
        var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
        string notrans = $"SK{DateTime.Now:yyMMddHHmmss}";
        decimal selisih = req.JmlSetor - (req.SaldoAwal + req.JmlTransTunai);

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("""
                INSERT INTO SETORAN_KASIR (NOTRANS, KODE_KARYAWAN, TGL_MASUK, TGL_KELUAR, JAM_MASUK, JAM_KELUAR, SALDO_AWAL, JML_SETOR, JML_TRANS_TUNAI, SELISIH, CATATAN, STATUS)
                VALUES (@No, @Kd, CURRENT_DATE, CURRENT_DATE, CURRENT_TIME, CURRENT_TIME, @Awal, @Setor, @Tunai, @Sel, @Cat, 'Selesai')
                """, new { No = notrans, Kd = kdKar, Awal = req.SaldoAwal, Setor = req.JmlSetor, Tunai = req.JmlTransTunai, Sel = selisih, Cat = req.Catatan ?? "" }, tx);

            int tno = 1;
            foreach (var d in req.Denominations)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO SETORAN_KASIR_DETIL (NOTRANS, TNO, JENIS, NOMINAL, JML, SUBTOTAL)
                    VALUES (@No, @Tno, @Jns, @Nom, @Jml, @Sub)
                    """, new { No = notrans, Tno = tno++, Jns = d.Jenis, Nom = d.Nominal, Jml = d.Jml, Sub = d.Nominal * d.Jml }, tx);
            }
        });

        return Ok(ApiResponse<object>.Ok(new { Notrans = notrans, Selisih = selisih }));
    }
}

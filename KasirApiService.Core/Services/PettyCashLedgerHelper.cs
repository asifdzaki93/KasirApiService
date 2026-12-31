using System.Data;
using Dapper;

namespace KasirApiService.Core.Services;

/// <summary>
/// Helper atomik untuk pencatatan & penghitungan ulang saldo berjalan pada tabel PETTY_CASH
/// (sinkron dengan alur KASIR.exe: KANTOR, BANK, dll. serta JENISNERACA untuk Laba Bersih).
/// </summary>
public static class PettyCashLedgerHelper
{
    public static readonly string[] ValidJenisNeraca =
    [
        "",
        "PENDAPATAN NON OPERASIONAL",
        "PENDAPATAN dan MODAL",
        "BIAYA OPERASIONAL",
        "BIAYA UMUM DAN ADMINISTRASI",
        "BIAYA LANGSUNG",
        "Biaya Gaji, Upah dan Lain-Lain"
    ];

    public static string ResolveDefaultCashGroup(string? requestedGroup, string? caraBayar)
    {
        if (!string.IsNullOrWhiteSpace(requestedGroup))
            return requestedGroup.Trim();
        var cb = (caraBayar ?? string.Empty).Trim();
        if (cb.Contains("Transfer", StringComparison.OrdinalIgnoreCase)
            || cb.Contains("Bank", StringComparison.OrdinalIgnoreCase)
            || cb.Contains("QRIS", StringComparison.OrdinalIgnoreCase)
            || cb.Contains("Kartu", StringComparison.OrdinalIgnoreCase)
            || cb.Contains("Debet", StringComparison.OrdinalIgnoreCase)
            || cb.Contains("Giro", StringComparison.OrdinalIgnoreCase))
        {
            return "Bank";
        }
        return "Kantor";
    }

    public static async Task<string> GetActivePeriodAsync(IDbConnection conn, IDbTransaction tx)
    {
        var periode = await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1",
            transaction: tx);
        return string.IsNullOrWhiteSpace(periode) ? DateTime.Now.ToString("yyyyMM") : periode.Trim();
    }

    public static async Task<bool> IsPeriodClosedAsync(IDbConnection conn, IDbTransaction tx, string? periode)
    {
        if (string.IsNullOrWhiteSpace(periode)) return false;
        var aktif = await conn.ExecuteScalarAsync<int?>(
            "SELECT FIRST 1 COALESCE(AKTIF, 1) FROM PERIODE WHERE UPPER(TRIM(KODE_PERIODE)) = UPPER(@P)",
            new { P = periode.Trim() }, tx);
        return aktif.HasValue && aktif.Value == 0;
    }

    public static async Task<(long Tid, string Notrans)> InsertEntryAsync(
        IDbConnection conn,
        IDbTransaction tx,
        string kelompok,
        string jenis,
        decimal nominal,
        string keterangan,
        string kodeKaryawan,
        string namaKaryawan,
        DateTime? tgl = null,
        string? noInvoice = null,
        string? jenisBiaya = null,
        string? jenisNeraca = null,
        string? kodePemasok = null,
        string? customPrefixTag = null)
    {
        if (string.IsNullOrWhiteSpace(kelompok))
            throw new ArgumentException("Kelompok kas wajib diisi.");
        if (nominal <= 0m)
            throw new ArgumentException("Nominal kas harus lebih besar dari 0.");
        if (string.IsNullOrWhiteSpace(keterangan))
            throw new ArgumentException("Keterangan transaksi kas wajib diisi.");

        string jnsNorm;
        if (jenis.Equals("Masuk", StringComparison.OrdinalIgnoreCase)) jnsNorm = "Masuk";
        else if (jenis.Equals("Keluar", StringComparison.OrdinalIgnoreCase)) jnsNorm = "Keluar";
        else throw new ArgumentException("Jenis kas harus 'Masuk' atau 'Keluar'.");

        var prefikRaw = await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 TRIM(PREFIK_PETTY) FROM SETING", transaction: tx);
        var prefik = string.IsNullOrWhiteSpace(prefikRaw) ? "PC" : prefikRaw.Trim();
        var tid = await conn.ExecuteScalarAsync<long>(
            "SELECT GEN_ID(GEN_PETTY_CASH_ID, 1) FROM RDB$DATABASE", transaction: tx);
        var effDate = (tgl ?? DateTime.Today).Date;
        var tag = string.IsNullOrWhiteSpace(customPrefixTag) ? prefik : $"{prefik}{customPrefixTag}";
        var no = $"{tag}{effDate:yyMMdd}{tid:D6}";
        if (no.Length > 20) no = $"{prefik}{effDate:yyMMdd}{tid:D5}";

        var periode = await GetActivePeriodAsync(conn, tx);
        decimal masuk = jnsNorm == "Masuk" ? nominal : 0m;
        decimal keluar = jnsNorm == "Keluar" ? nominal : 0m;
        string kelTrim = kelompok.Trim();
        string inv = string.IsNullOrWhiteSpace(noInvoice) ? no : noInvoice.Trim();
        if (inv.Length > 30) inv = inv[..30];
        string ket = keterangan.Trim();
        if (ket.Length > 200) ket = ket[..200];

        await conn.ExecuteAsync("""
            INSERT INTO PETTY_CASH
                (TID, NOTRANS, KODE, KELOMPOK, TGL_INPUT, NOINVOICE, JENIS, KODE_KARYAWAN, NAMA_KARYAWAN,
                 KETERANGAN, KAS_MASUK, KAS_KELUAR, JENIS_BIAYA, JENISNERACA, KODE_PEMASOK, SALDO, TGL, PERIODE)
            VALUES
                (@Tid, @No, @Kode, @Kel, CURRENT_DATE, @Inv, @Jns, @KdKar, @NmKar,
                 @Ket, @Masuk, @Keluar, @JnsBiaya, @JnsNeraca, @KdSup, 0, @Tgl, @Periode)
            """, new
        {
            Tid = tid,
            No = no,
            Kode = prefik,
            Kel = kelTrim,
            Inv = inv,
            Jns = jnsNorm,
            KdKar = kodeKaryawan,
            NmKar = namaKaryawan,
            Ket = ket,
            Masuk = masuk,
            Keluar = keluar,
            JnsBiaya = (jenisBiaya ?? string.Empty).Trim(),
            JnsNeraca = (jenisNeraca ?? string.Empty).Trim(),
            KdSup = (kodePemasok ?? string.Empty).Trim(),
            Tgl = effDate,
            Periode = periode
        }, tx);

        await RecalculateGroupBalanceAsync(conn, tx, kelTrim);
        return (tid, no);
    }

    public static async Task RecalculateGroupBalanceAsync(IDbConnection conn, IDbTransaction tx, string kelompok)
    {
        var rows = (await conn.QueryAsync<dynamic>("""
            SELECT TID, COALESCE(KAS_MASUK, 0) AS KAS_MASUK, COALESCE(KAS_KELUAR, 0) AS KAS_KELUAR
            FROM PETTY_CASH
            WHERE UPPER(TRIM(KELOMPOK)) = UPPER(@Kel)
            ORDER BY COALESCE(TGL, TGL_INPUT) ASC, TID ASC
            """, new { Kel = kelompok.Trim() }, tx)).ToList();

        decimal running = 0m;
        foreach (var r in rows)
        {
            long tid = Convert.ToInt64(r.TID);
            running += Convert.ToDecimal(r.KAS_MASUK) - Convert.ToDecimal(r.KAS_KELUAR);
            await conn.ExecuteAsync(
                "UPDATE PETTY_CASH SET SALDO = @Saldo WHERE TID = @Tid",
                new { Saldo = running, Tid = tid }, tx);
        }
    }
}


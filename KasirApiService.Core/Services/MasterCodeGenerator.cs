using System.Data.Common;
using Dapper;

namespace KasirApiService.Core.Services;

public sealed record GeneratedPluResult(
    string KodeBarang,
    string KodeCari,
    string Barcode,
    string Divisi,
    string Kelompok);

/// <summary>
/// Sumber tunggal (single source of truth) seluruh aturan penomoran otomatis KASIR.exe:
/// - Barang (PLU): {DivIdx:D2}{KelIdx:D3}{Seq:D5}
/// - Pemasok: S{Seq:D4}
/// - Pelanggan: C{Seq:D4}
/// - Karyawan: E{Seq:D4}
/// - Divisi: {Seq:D2}
/// - Kelompok: {Seq:D3}
/// - Rak: {Seq:D3}
/// - Cabang: {Seq:D3}
/// - Gudang: GD{Seq:D2}
/// - Jasa / Service: SV{Seq:D4}
/// - Promo Periode &amp; Total: PR{yyyyMM}{Seq:D5}
/// - Voucher: VR{yyyyMM}{Seq:D5}
/// - Mutasi Cabang: TM{yyMMdd}{Seq:D5}
/// - Tukar Poin: GF{yyMMdd}{Seq:D5}
/// - Hadiah Member: HD{yyMMdd}{Seq:D5}
/// </summary>
public static class MasterCodeGenerator
{
    public static async Task<GeneratedPluResult> ComputeNextPluAsync(
        DbConnection conn,
        string? divisi,
        string? kelompok,
        DbTransaction? tx = null)
    {
        string divKode = string.IsNullOrWhiteSpace(divisi)
            ? (await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_DIVISI) FROM DIVISI ORDER BY KODE_DIVISI", transaction: tx) ?? "01")
            : divisi.Trim();
        string kelKode = string.IsNullOrWhiteSpace(kelompok)
            ? (await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_KELOMPOK) FROM KELOMPOK WHERE TRIM(KODE_DIVISI) = @D ORDER BY KODE_KELOMPOK", new { D = divKode }, tx)
                ?? await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_KELOMPOK) FROM KELOMPOK ORDER BY KODE_KELOMPOK", transaction: tx)
                ?? "001")
            : kelompok.Trim();

        string divIdx = (await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 COALESCE(NULLIF(TRIM(KODE_INDEX), ''), TRIM(KODE_DIVISI)) FROM DIVISI WHERE TRIM(KODE_DIVISI) = @D",
            new { D = divKode }, tx)) ?? divKode;
        string kelIdx = (await conn.ExecuteScalarAsync<string?>(
            "SELECT FIRST 1 COALESCE(NULLIF(TRIM(KODE_INDEX), ''), TRIM(KODE_KELOMPOK)) FROM KELOMPOK WHERE TRIM(KODE_KELOMPOK) = @K",
            new { K = kelKode }, tx)) ?? kelKode;

        divIdx = divIdx.Trim().PadLeft(2, '0');
        if (divIdx.Length > 2) divIdx = divIdx[^2..];
        kelIdx = kelIdx.Trim().PadLeft(3, '0');
        if (kelIdx.Length > 3) kelIdx = kelIdx[^3..];

        string prefix = $"{divIdx}{kelIdx}";
        var existingCodes = await conn.QueryAsync<string>(
            "SELECT TRIM(KODE_BARANG) FROM BARANG WHERE KODE_BARANG STARTING WITH @P",
            new { P = prefix }, tx);

        int maxSeq = 0;
        foreach (var c in existingCodes)
        {
            if (c.Length >= prefix.Length + 1 && int.TryParse(c[prefix.Length..], out int seq) && seq > maxSeq)
                maxSeq = seq;
        }

        var existingCari = await conn.QueryAsync<string?>(
            "SELECT TRIM(KODE_CARI) FROM BARANG WHERE TRIM(DIVISI) = @D AND TRIM(KELOMPOK) = @K AND KODE_CARI IS NOT NULL",
            new { D = divKode, K = kelKode }, tx);
        foreach (var c in existingCari)
        {
            if (!string.IsNullOrWhiteSpace(c) && int.TryParse(c, out int seq) && seq > maxSeq)
                maxSeq = seq;
        }

        int nextSeq = maxSeq + 1;
        string kodeCari = nextSeq.ToString("D5");
        string kodeBarang = $"{prefix}{kodeCari}";

        while (await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)",
            new { K = kodeBarang }, tx) > 0)
        {
            nextSeq++;
            kodeCari = nextSeq.ToString("D5");
            kodeBarang = $"{prefix}{kodeCari}";
        }

        int barcodeSameAsCode = await conn.ExecuteScalarAsync<int?>(
            "SELECT FIRST 1 COALESCE(BARCODE_SM_KODE, 1) FROM SETING", transaction: tx) ?? 1;

        return new GeneratedPluResult(
            KodeBarang: kodeBarang,
            KodeCari: kodeCari,
            Barcode: barcodeSameAsCode == 1 ? kodeBarang : "",
            Divisi: divKode,
            Kelompok: kelKode);
    }

    public static async Task<string> ComputeNextPrefixedSeqAsync(
        DbConnection conn,
        string table,
        string column,
        string prefix,
        int digits,
        DbTransaction? tx = null,
        bool numericOnlyWhenEmptyPrefix = true)
    {
        var codes = await conn.QueryAsync<string>($"SELECT TRIM({column}) FROM {table}", transaction: tx);
        int maxNum = 0;
        foreach (var raw in codes)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var s = raw.Trim();
            if (string.IsNullOrEmpty(prefix))
            {
                if (numericOnlyWhenEmptyPrefix)
                {
                    if (int.TryParse(s, out int exact) && exact > maxNum)
                        maxNum = exact;
                }
                else
                {
                    var onlyDigits = new string(s.Where(char.IsDigit).ToArray());
                    if (onlyDigits.Length > 0 && int.TryParse(onlyDigits, out int n) && n > maxNum)
                        maxNum = n;
                }
            }
            else if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(s[prefix.Length..], out int n) && n > maxNum)
            {
                maxNum = n;
            }
        }

        int next = maxNum + 1;
        string fmt = $"D{digits}";
        string kode = $"{prefix}{next.ToString(fmt)}";
        while (await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM {table} WHERE UPPER(TRIM({column})) = UPPER(@K)",
            new { K = kode }, tx) > 0)
        {
            next++;
            kode = $"{prefix}{next.ToString(fmt)}";
        }
        return kode;
    }

    public static async Task<string> ComputeNextDatedSeqAsync(
        DbConnection conn,
        string table,
        string column,
        string prefix,
        string dateToken,
        int digits,
        DbTransaction? tx = null)
    {
        string head = $"{prefix}{dateToken}";
        var codes = await conn.QueryAsync<string>(
            $"SELECT TRIM({column}) FROM {table} WHERE UPPER(TRIM({column})) STARTING WITH UPPER(@P)",
            new { P = head }, tx);

        int maxNum = 0;
        foreach (var raw in codes)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var s = raw.Trim();
            if (s.Length > head.Length && int.TryParse(s[head.Length..], out int n) && n > maxNum)
                maxNum = n;
        }

        int next = maxNum + 1;
        string fmt = $"D{digits}";
        string kode = $"{head}{next.ToString(fmt)}";
        while (await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM {table} WHERE UPPER(TRIM({column})) = UPPER(@K)",
            new { K = kode }, tx) > 0)
        {
            next++;
            kode = $"{head}{next.ToString(fmt)}";
        }
        return kode;
    }

    // Master Utama
    public static Task<string> ComputeNextSupplierCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "PEMASOK", "KODE_PEMASOK", "S", 4, tx);

    public static Task<string> ComputeNextCustomerCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "PELANGGAN", "KODE_PELANGGAN", "C", 4, tx);

    public static Task<string> ComputeNextEmployeeCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "KARYAWAN", "KODE_KARYAWAN", "E", 4, tx);

    // Master Referensi
    public static Task<string> ComputeNextDivisionCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "DIVISI", "KODE_DIVISI", "", 2, tx, numericOnlyWhenEmptyPrefix: false);

    public static Task<string> ComputeNextGroupCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "KELOMPOK", "KODE_KELOMPOK", "", 3, tx, numericOnlyWhenEmptyPrefix: false);

    public static Task<string> ComputeNextRackCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "RAK", "KODE_RAK", "", 3, tx, numericOnlyWhenEmptyPrefix: false);

    public static Task<string> ComputeNextBranchCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "CABANG", "KODE_CABANG", "", 3, tx, numericOnlyWhenEmptyPrefix: false);

    public static async Task<string> ComputeNextWarehouseCodeAsync(DbConnection conn, DbTransaction? tx = null)
    {
        var refCodes = await conn.QueryAsync<string>("SELECT TRIM(KODE_GUDANG) FROM GUDANG", transaction: tx);
        var stkCodes = await conn.QueryAsync<string>("SELECT DISTINCT TRIM(KODE_GUDANG) FROM STOK_BARANG_GUDANG", transaction: tx);
        int maxNum = 0;
        foreach (var raw in refCodes.Concat(stkCodes))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var s = raw.Trim();
            if (s.StartsWith("GD", StringComparison.OrdinalIgnoreCase) && int.TryParse(s[2..], out int n) && n > maxNum)
                maxNum = n;
        }
        int next = maxNum + 1;
        string kode = $"GD{next:D2}";
        while (await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM GUDANG WHERE UPPER(TRIM(KODE_GUDANG)) = UPPER(@K)",
            new { K = kode }, tx) > 0)
        {
            next++;
            kode = $"GD{next:D2}";
        }
        return kode;
    }

    public static Task<string> ComputeNextServiceCodeAsync(DbConnection conn, DbTransaction? tx = null) =>
        ComputeNextPrefixedSeqAsync(conn, "SERVICE", "KODE_SERVICE", "SV", 4, tx);

    // Promo & Voucher (PR{yyyyMM}{D5}, VR{yyyyMM}{D5})
    public static async Task<string> ComputeNextPromoCodeAsync(DbConnection conn, DbTransaction? tx = null, DateTime? date = null)
    {
        string month = (date ?? DateTime.Today).ToString("yyyyMM");
        string head = $"PR{month}";
        var c1 = await conn.QueryAsync<string>(
            "SELECT TRIM(KODE_PROMO) FROM BARANG_DISKON_PROMO WHERE UPPER(TRIM(KODE_PROMO)) STARTING WITH UPPER(@P)",
            new { P = head }, tx);
        var c2 = await conn.QueryAsync<string>(
            "SELECT TRIM(KODE_PROMO) FROM BARANG_DISKON_TOTAL WHERE UPPER(TRIM(KODE_PROMO)) STARTING WITH UPPER(@P)",
            new { P = head }, tx);

        int maxNum = 0;
        foreach (var raw in c1.Concat(c2))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var s = raw.Trim();
            if (s.Length > head.Length && int.TryParse(s[head.Length..], out int n) && n > maxNum)
                maxNum = n;
        }
        int next = maxNum + 1;
        string kode = $"{head}{next:D5}";
        while (await conn.ExecuteScalarAsync<int>(
            "SELECT (SELECT COUNT(*) FROM BARANG_DISKON_PROMO WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@K)) + (SELECT COUNT(*) FROM BARANG_DISKON_TOTAL WHERE UPPER(TRIM(KODE_PROMO)) = UPPER(@K)) FROM RDB$DATABASE",
            new { K = kode }, tx) > 0)
        {
            next++;
            kode = $"{head}{next:D5}";
        }
        return kode;
    }

    public static Task<string> ComputeNextVoucherCodeAsync(DbConnection conn, DbTransaction? tx = null, DateTime? date = null) =>
        ComputeNextDatedSeqAsync(conn, "VOUCHER", "KODE_VOUCHER", "VR", (date ?? DateTime.Today).ToString("yyyyMM"), 5, tx);

    // Transaksi Harian Tambahan (TM{yyMMdd}{D5}, GF{yyMMdd}{D5}, HD{yyMMdd}{D5})
    public static Task<string> ComputeNextBranchMutationCodeAsync(DbConnection conn, DbTransaction? tx = null, DateTime? date = null) =>
        ComputeNextDatedSeqAsync(conn, "MUTASI_CABANG", "KODE_MUTASI", "TM", (date ?? DateTime.Today).ToString("yyMMdd"), 5, tx);

    public static Task<string> ComputeNextPointRedeemCodeAsync(DbConnection conn, DbTransaction? tx = null, DateTime? date = null) =>
        ComputeNextDatedSeqAsync(conn, "PELANGGAN_TUKAR_POIN", "NOTRANS", "GF", (date ?? DateTime.Today).ToString("yyMMdd"), 5, tx);

    public static Task<string> ComputeNextMemberGiftCodeAsync(DbConnection conn, DbTransaction? tx = null, DateTime? date = null) =>
        ComputeNextDatedSeqAsync(conn, "PELANGGAN_HADIAH", "NOTRANS", "HD", (date ?? DateTime.Today).ToString("yyMMdd"), 5, tx);
}

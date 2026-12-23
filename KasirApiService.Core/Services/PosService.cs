using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;

namespace KasirApiService.Core.Services;

public sealed class PosService
{
    private readonly IFirebirdDbFactory _db;
    private readonly PricingPromoService _pricing;

    public PosService(IFirebirdDbFactory db, PricingPromoService pricing)
    {
        _db = db;
        _pricing = pricing;
    }

    public async Task<object> CreateSaleAsync(CreateSaleRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (req.Items.Count == 0)
            throw new ArgumentException("Daftar item transaksi tidak boleh kosong.");

        // Resolve quotes before opening write transaction
        var quotes = new List<(SaleItemRequest Req, ItemPriceQuote Quote)>();
        foreach (var item in req.Items)
        {
            var q = await _pricing.QuoteItemAsync(item.KodeBarang, item.Qty, req.KodePelanggan, item.SatuanJual)
                ?? throw new KeyNotFoundException($"Barang '{item.KodeBarang}' tidak ditemukan.");
            if (item.HargaJualOverride.HasValue && item.HargaJualOverride.Value > 0)
            {
                q.HargaSatuan = item.HargaJualOverride.Value;
                q.DiskonPersen = item.DiskonPersen;
                q.DiskonNominal = item.DiskonNominal > 0
                    ? item.DiskonNominal
                    : Math.Round(q.HargaSatuan * item.Qty * (item.DiskonPersen / 100m), 2);
                q.Subtotal = Math.Max(0, (q.HargaSatuan * item.Qty) - q.DiskonNominal);
            }
            else if (item.DiskonNominal > 0 || item.DiskonPersen > 0)
            {
                q.DiskonPersen = item.DiskonPersen;
                q.DiskonNominal = item.DiskonNominal > 0
                    ? item.DiskonNominal
                    : Math.Round(q.HargaSatuan * item.Qty * (item.DiskonPersen / 100m), 2);
                q.Subtotal = Math.Max(0, (q.HargaSatuan * item.Qty) - q.DiskonNominal);
            }
            quotes.Add((item, q));
        }

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var seting = await conn.QueryFirstAsync<dynamic>(
                "SELECT FIRST 1 TRIM(PREFIK_JUAL) AS PREFIK_JUAL, TRIM(GUDANG_PENJUALAN) AS GUDANG_PENJUALAN, COALESCE(NILAI_POIN, 0) AS NILAI_POIN FROM SETING",
                transaction: tx);
            string prefik = Convert.ToString(seting.PREFIK_JUAL) ?? "TS";
            decimal nilaiSatuPoin = Convert.ToDecimal(seting.NILAI_POIN ?? 0m);
            string gudang = string.IsNullOrWhiteSpace(req.KodeGudang)
                ? (Convert.ToString(seting.GUDANG_PENJUALAN) ?? "GD01")
                : req.KodeGudang.Trim();

            var kdPelClean = string.IsNullOrWhiteSpace(req.KodePelanggan) ? "Tunai" : req.KodePelanggan.Trim();

            // Validasi Voucher bila dipakai
            if (!string.IsNullOrWhiteSpace(req.KodeVoucher) && req.NilaiVoucher > 0)
            {
                var v = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 STATUS, TGL_MULAI, TGL_AKHIR, COALESCE(JML, 0) AS JML, COALESCE(PENUKARAN, 0) AS PENUKARAN FROM VOUCHER WHERE UPPER(TRIM(KODE_VOUCHER)) = UPPER(@Kv)",
                    new { Kv = req.KodeVoucher.Trim() }, tx)
                    ?? throw new InvalidOperationException($"Voucher '{req.KodeVoucher}' tidak ditemukan.");
                int vStatus = Convert.ToInt32(v.STATUS ?? 0);
                if (vStatus != 1)
                    throw new InvalidOperationException($"Voucher '{req.KodeVoucher}' tidak aktif.");
                DateTime? tMulai = v.TGL_MULAI is null or DBNull ? null : Convert.ToDateTime(v.TGL_MULAI).Date;
                DateTime? tAkhir = v.TGL_AKHIR is null or DBNull ? null : Convert.ToDateTime(v.TGL_AKHIR).Date;
                if ((tMulai.HasValue && DateTime.Today < tMulai.Value) || (tAkhir.HasValue && DateTime.Today > tAkhir.Value))
                    throw new InvalidOperationException($"Voucher '{req.KodeVoucher}' di luar masa berlaku.");
                int jml = Convert.ToInt32(v.JML ?? 0);
                int pakai = Convert.ToInt32(v.PENUKARAN ?? 0);
                if (jml > 0 && pakai >= jml)
                    throw new InvalidOperationException($"Kuota voucher '{req.KodeVoucher}' sudah habis.");
            }

            // Validasi Poin Tukar bila dipakai
            decimal nilaiPoinEfektif = req.NilaiPoin;
            if (req.PoinTukar > 0)
            {
                if (kdPelClean.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Penukaran poin hanya berlaku untuk pelanggan member.");
                var pel = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 COALESCE(POIN, 0) AS POIN, COALESCE(STPOIN, 0) AS STPOIN, EXPIRED FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                    new { Kp = kdPelClean }, tx)
                    ?? throw new KeyNotFoundException($"Pelanggan '{kdPelClean}' tidak ditemukan.");
                if (Convert.ToInt32(pel.STPOIN ?? 0) != 1)
                    throw new InvalidOperationException("Program poin untuk pelanggan ini tidak aktif.");
                DateTime? exp = pel.EXPIRED is null or DBNull ? null : Convert.ToDateTime(pel.EXPIRED).Date;
                if (exp.HasValue && exp.Value < DateTime.Today)
                    throw new InvalidOperationException($"Keanggotaan member telah kadaluarsa pada {exp.Value:dd/MM/yyyy}.");
                int saldoPoin = Convert.ToInt32(pel.POIN ?? 0);
                if (saldoPoin < req.PoinTukar)
                    throw new InvalidOperationException($"Saldo poin tidak cukup (tersedia {saldoPoin}, dibutuhkan {req.PoinTukar}).");
                if (nilaiPoinEfektif <= 0 && nilaiSatuPoin > 0)
                    nilaiPoinEfektif = req.PoinTukar * nilaiSatuPoin;
            }

            var periode = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1",
                transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>(
                "SELECT GEN_ID(GEN_TRANS_JUAL_ID, 0) + 1 FROM RDB$DATABASE",
                transaction: tx);
            string notrans = $"{prefik}{DateTime.Now:yyMMdd}{nextTid:D6}";

            decimal totalJual = quotes.Sum(x => x.Quote.Subtotal) - req.Potongan + req.BiayaLain + req.AdminKartuNilai;
            decimal totalBeli = quotes.Sum(x => x.Quote.HargaBeli * x.Quote.Qty);
            int statusTerbayar = req.CaraBayar.Equals("Kredit", StringComparison.OrdinalIgnoreCase) ? 0 : 1;

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_JUAL (
                    NOTRANS, TGL_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR,
                    KODE_KARYAWAN, NAMA_KARYAWAN, DISKON, POTONGAN, BIAYA_LAIN,
                    JML_CICILAN, TGL_JTH_TEMPO, TOTAL_KREDIT, JML_BAYAR, STATUS_TERBAYAR,
                    KODE_PERIODE, KODE_VOUCHER, NILAI_VOUCHER, JNS_KARTU, KODE_BANK,
                    NO_REF_BANK, NILAI_KARTU, POIN_TUKAR, NILAI_POIN, TOTAL_TRANS,
                    DIBAYAR, ADMIN_KARTU_NILAI, ADMIN_KARTU_PERSEN, KODE_GUDANG, TOTALHRGBELI
                ) VALUES (
                    @Notrans, CURRENT_DATE, @KdPel, @NmPel, @Kode, @CaraBayar,
                    @KdKar, @NmKar, @Diskon, @Potongan, @BiayaLain,
                    @JmlCicilan, @TglJthTempo, @TotalKredit, @JmlBayar, @StatusTerbayar,
                    @Periode, @KdVoucher, @NilaiVoucher, @JnsKartu, @KdBank,
                    @NoRefBank, @NilaiKartu, @PoinTukar, @NilaiPoin, @TotalTrans,
                    @Dibayar, @AdminKartuNilai, @AdminKartuPersen, @Gudang, @TotalHrgBeli
                )
                """, new
            {
                Notrans = notrans,
                KdPel = string.IsNullOrWhiteSpace(req.KodePelanggan) ? "Tunai" : req.KodePelanggan.Trim(),
                NmPel = string.IsNullOrWhiteSpace(req.NamaPelanggan) ? "Tunai" : req.NamaPelanggan.Trim(),
                Kode = prefik,
                req.CaraBayar,
                KdKar = kodeKaryawan,
                NmKar = namaKaryawan,
                Diskon = req.DiskonPersen,
                req.Potongan,
                req.BiayaLain,
                req.JmlCicilan,
                TglJthTempo = req.TglJatuhTempo?.Date,
                TotalKredit = statusTerbayar == 0 ? totalJual : 0m,
                JmlBayar = totalJual,
                StatusTerbayar = statusTerbayar,
                Periode = periode,
                KdVoucher = req.KodeVoucher,
                req.NilaiVoucher,
                JnsKartu = req.JenisKartu,
                KdBank = req.KodeBank,
                req.NoRefBank,
                req.NilaiKartu,
                req.PoinTukar,
                NilaiPoin = nilaiPoinEfektif,
                TotalTrans = totalJual,
                req.Dibayar,
                req.AdminKartuNilai,
                req.AdminKartuPersen,
                Gudang = gudang,
                TotalHrgBeli = totalBeli
            }, tx);

            int urutan = 1;
            foreach (var (item, q) in quotes)
            {
                // Insert detail: Firebird trigger TRANS_JUAL_DETIL_RELASI + TRANS_JUAL_DETIL_UPDATE_STOK
                // will automatically update BARANG.STOK_KELUAR and BARANG.STOK_AKHIR when JENIS=0 AND TJUAL=1.
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL_DETIL (
                        NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, HRG_BELI, SATUAN, HRG_JUAL,
                        QTY, SATUAN_JUAL, HRG_JUAL2, QTY_JUAL, DISKON_PERSEN, DISKON,
                        JML_RETUR, SUBTOTAL, JENIS, KODE_GUDANG, TGL_JUAL, TJUAL
                    ) VALUES (
                        @Notrans, @Urutan, @KdBrg, @NmBrg, @HrgBeli, @Satuan, @HrgJual,
                        @Qty, @SatuanJual, @HrgJual2, @QtyJual, @DiskonPersen, @Diskon,
                        0, @Subtotal, 0, @Gudang, CURRENT_DATE, 1
                    )
                    """, new
                {
                    Notrans = notrans,
                    Urutan = urutan++,
                    KdBrg = q.KodeBarang,
                    NmBrg = q.NamaBarang,
                    HrgBeli = q.HargaBeli,
                    q.Satuan,
                    HrgJual = q.HargaSatuan,
                    Qty = item.Qty,
                    SatuanJual = q.Satuan,
                    HrgJual2 = q.HargaSatuan,
                    QtyJual = item.Qty,
                    q.DiskonPersen,
                    Diskon = q.DiskonNominal,
                    q.Subtotal,
                    Gudang = gudang
                }, tx);

                // Update STOK_BARANG_GUDANG (trigger is INACTIVE)
                await UpdateGudangStockAsync(conn, tx, periode, gudang, q.KodeBarang, 0, item.Qty);

                // Write KARTU_STOK (trigger is INACTIVE)
                await InsertKartuStokAsync(conn, tx, periode, q.KodeBarang, q.NamaBarang, notrans, 0, item.Qty);
            }

            // Handle Voucher usage (commented out in Firebird trigger)
            if (!string.IsNullOrWhiteSpace(req.KodeVoucher) && req.NilaiVoucher > 0)
            {
                await conn.ExecuteAsync(
                    "UPDATE VOUCHER SET PENUKARAN = COALESCE(PENUKARAN, 0) + 1 WHERE TRIM(KODE_VOUCHER) = @Kv",
                    new { Kv = req.KodeVoucher.Trim() }, tx);
                await conn.ExecuteAsync("""
                    INSERT INTO VOUCHER_PAKAI (KODE_VOUCHER, KODE_PELANGGAN, TGL_PENUKARAN, JAM_PENUKARAN, NOTRANS)
                    VALUES (@Kv, @Kp, CURRENT_DATE, CURRENT_TIME, @Notrans)
                    """, new { Kv = req.KodeVoucher.Trim(), Kp = kdPelClean, Notrans = notrans }, tx);
            }

            // Deduct customer points (trigger TRANS_JUAL_RELASI inserts POIN_PAKAI automatically)
            if (req.PoinTukar > 0 && !kdPelClean.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
            {
                await conn.ExecuteAsync(
                    "UPDATE PELANGGAN SET POIN = COALESCE(POIN, 0) - @P WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                    new { P = req.PoinTukar, Kp = kdPelClean }, tx);
            }

            // Handle Credit Installments
            if (statusTerbayar == 0 && req.JmlCicilan > 0)
            {
                decimal perCicilan = Math.Round(totalJual / req.JmlCicilan, 2);
                var baseDate = req.TglJatuhTempo ?? DateTime.Today.AddMonths(1);
                for (int i = 1; i <= req.JmlCicilan; i++)
                {
                    await conn.ExecuteAsync("""
                        INSERT INTO TRANS_JUAL_CICILAN (NOTRANS, SETORANKE, TGLSETOR, JMLBAYAR, JMLTERBAYAR, TERBAYAR, KODE_KARYAWAN, NAMA_KARYAWAN)
                        VALUES (@Notrans, @Ke, @TglSetor, @Jml, 0, 0, @KdKar, @NmKar)
                        """, new
                    {
                        Notrans = notrans,
                        Ke = i,
                        TglSetor = baseDate.AddMonths(i - 1).Date,
                        Jml = perCicilan,
                        KdKar = kodeKaryawan,
                        NmKar = namaKaryawan
                    }, tx);
                }
            }

            return new
            {
                Notrans = notrans,
                TotalTrans = totalJual,
                Dibayar = req.Dibayar,
                Kembalian = Math.Max(0, req.Dibayar - totalJual),
                ItemCount = quotes.Count,
                Periode = periode,
                Gudang = gudang
            };
        });
    }

    public static async Task UpdateGudangStockAsync(
        FbConnection conn, FbTransaction tx, string periode, string gudang, string kodeBarang, decimal masuk, decimal keluar)
    {
        var exists = await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM STOK_BARANG_GUDANG
            WHERE TRIM(KODE_PERIODE) = @P AND TRIM(KODE_GUDANG) = @G AND TRIM(KODE_BARANG) = @B
            """, new { P = periode, G = gudang, B = kodeBarang }, tx);

        if (exists > 0)
        {
            await conn.ExecuteAsync("""
                UPDATE STOK_BARANG_GUDANG
                SET STOK_MASUK = COALESCE(STOK_MASUK, 0) + @M,
                    STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @K,
                    STOK_AKHIR = COALESCE(STOK_AWAL, 0) + (COALESCE(STOK_MASUK, 0) + @M) - (COALESCE(STOK_KELUAR, 0) + @K) + COALESCE(STOK_OPNAME, 0)
                WHERE TRIM(KODE_PERIODE) = @P AND TRIM(KODE_GUDANG) = @G AND TRIM(KODE_BARANG) = @B
                """, new { P = periode, G = gudang, B = kodeBarang, M = masuk, K = keluar }, tx);
        }
        else
        {
            await conn.ExecuteAsync("""
                INSERT INTO STOK_BARANG_GUDANG (KODE_PERIODE, KODE_GUDANG, KODE_BARANG, STOK_AWAL, STOK_MASUK, STOK_KELUAR, STOK_OPNAME, STOK_AKHIR)
                VALUES (@P, @G, @B, 0, @M, @K, 0, @Akhir)
                """, new { P = periode, G = gudang, B = kodeBarang, M = masuk, K = keluar, Akhir = masuk - keluar }, tx);
        }
    }

    public static async Task InsertKartuStokAsync(
        FbConnection conn, FbTransaction tx, string periode, string kodeBarang, string namaBarang, string notrans, decimal masuk, decimal keluar)
    {
        var tid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_KARTU_STOK_ID, 1) FROM RDB$DATABASE", transaction: tx);
        var lastAkhir = await conn.ExecuteScalarAsync<decimal?>(
            "SELECT FIRST 1 STOK_AKHIR FROM KARTU_STOK WHERE TRIM(KODE_BARANG) = @B ORDER BY TID DESC",
            new { B = kodeBarang }, tx) ?? 0m;

        var stokAkhir = lastAkhir + masuk - keluar;
        await conn.ExecuteAsync("""
            INSERT INTO KARTU_STOK (TID, KODE_BARANG, NAMA_BARANG, NOTRANS, TGL_TRANS, STOK_AWAL, STOK_MASUK, STOK_KELUAR, STOK_AKHIR, KODE_PERIODE)
            VALUES (@Tid, @Kd, @Nm, @No, CURRENT_DATE, @Awal, @Masuk, @Keluar, @Akhir, @Periode)
            """, new
        {
            Tid = tid,
            Kd = kodeBarang,
            Nm = namaBarang,
            No = notrans,
            Awal = lastAkhir,
            Masuk = masuk,
            Keluar = keluar,
            Akhir = stokAkhir,
            Periode = periode
        }, tx);
    }

    public async Task<string> SavePendingAsync(PendingSaleRequest req)
    {
        if (req.Items.Count == 0) throw new ArgumentException("Item pending kosong.");
        string notrans = string.IsNullOrWhiteSpace(req.Notrans) ? $"PND{DateTime.Now:yyMMddHHmmss}" : req.Notrans.Trim();

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("DELETE FROM TRANS_PENDING WHERE TRIM(NOTRANS) = @N", new { N = notrans }, tx);
            int urutan = 1;
            foreach (var item in req.Items)
            {
                var q = await _pricing.QuoteItemAsync(item.KodeBarang, item.Qty, req.KodePelanggan, item.SatuanJual)
                    ?? throw new KeyNotFoundException($"Barang '{item.KodeBarang}' tidak ditemukan.");
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_PENDING (NOTRANS, URUTAN, KODE_PELANGGAN, NAMA_PELANGGAN, CARA_BAYAR, KODE_BARANG, NAMA_BARANG, HRG_BELI, HRG_JUAL, KODE_SATUAN, QTY, DISKON, SUBTOTAL)
                    VALUES (@No, @Ur, @Kp, @Np, @Cb, @Kb, @Nb, @Hb, @Hj, @Sat, @Qty, @Disc, @Sub)
                    """, new
                {
                    No = notrans, Ur = urutan++, Kp = req.KodePelanggan ?? "Tunai", Np = req.NamaPelanggan ?? "Tunai",
                    Cb = req.CaraBayar, Kb = q.KodeBarang, Nb = q.NamaBarang, Hb = q.HargaBeli, Hj = q.HargaSatuan,
                    Sat = q.Satuan, Qty = item.Qty, Disc = q.DiskonNominal, Sub = q.Subtotal
                }, tx);
            }
        });
        return notrans;
    }

    public async Task<object> CreateReturnAsync(SaleReturnRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (string.IsNullOrWhiteSpace(req.NoRefPenjualan))
            throw new ArgumentException("Nomor nota penjualan asal wajib diisi.");
        if (req.Items is null || req.Items.Count == 0)
            throw new ArgumentException("Item retur kosong.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var refNo = req.NoRefPenjualan.Trim();
            var orig = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 * FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @N", new { N = refNo }, tx)
                ?? throw new KeyNotFoundException($"Nota penjualan '{refNo}' tidak ditemukan.");

            var seting = await conn.QueryFirstAsync<dynamic>(
                "SELECT FIRST 1 TRIM(PREFIK_RETUR_JUAL) AS PREFIK, TRIM(GUDANG_PENJUALAN) AS GUDANG FROM SETING", transaction: tx);
            string prefik = Convert.ToString(seting.PREFIK) ?? "TR";
            string gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? (Convert.ToString(seting.GUDANG) ?? "GD01") : req.KodeGudang.Trim();
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx)
                ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_JUAL_ID, 0) + 1 FROM RDB$DATABASE", transaction: tx);
            DateTime tglRetur = (req.TglRetur ?? DateTime.Today).Date;
            string notrans = $"{prefik}{tglRetur:yyMMdd}{nextTid:D6}";

            decimal totalRetur = 0m;
            var details = new List<(string Kode, string Nama, string Sat, decimal HrgBeli, decimal HrgJual, decimal Qty)>();
            foreach (var it in req.Items)
            {
                if (it.Qty <= 0)
                    throw new ArgumentException($"Qty retur untuk '{it.KodeBarang}' harus lebih dari 0.");

                var d = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 * FROM TRANS_JUAL_DETIL WHERE TRIM(NOTRANS) = @N AND TRIM(KODE_BARANG) = @K",
                    new { N = refNo, K = it.KodeBarang.Trim() }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{it.KodeBarang}' tidak ada pada nota '{refNo}'.");

                decimal qtyAsal = Convert.ToDecimal(d.QTY ?? 0m);
                decimal alreadyRet = Convert.ToDecimal(d.JML_RETUR ?? 0m);
                decimal maxRet = Math.Max(0m, qtyAsal - alreadyRet);
                if (it.Qty > maxRet)
                    throw new InvalidOperationException($"Qty retur '{it.KodeBarang}' ({it.Qty:0.##}) melebihi sisa yang dapat diretur ({maxRet:0.##}).");

                decimal hrgJual = Convert.ToDecimal(d.HRG_JUAL);
                decimal hrgBeli = Convert.ToDecimal(d.HRG_BELI);
                totalRetur += hrgJual * it.Qty;
                details.Add((it.KodeBarang.Trim(), Convert.ToString(d.NAMA_BARANG) ?? it.KodeBarang, Convert.ToString(d.SATUAN) ?? "PCS", hrgBeli, hrgJual, it.Qty));
            }

            bool origCreditUnpaid = Convert.ToInt32(orig.STATUS_TERBAYAR ?? 1) == 0;
            string settlement = !string.IsNullOrWhiteSpace(req.MetodeRefund)
                ? req.MetodeRefund.Trim()
                : (origCreditUnpaid ? "Potong Piutang" : "Tunai");

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_JUAL (NOTRANS, TGL_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR, KODE_KARYAWAN, NAMA_KARYAWAN, NOREF, KODE_PERIODE, TOTAL_TRANS, DIBAYAR, STATUS_TERBAYAR, KODE_GUDANG)
                VALUES (@No, @Tgl, @Kp, @Np, @Kd, @Cb, @KdKar, @NmKar, @Ref, @Per, @Tot, @Tot, 1, @Gud)
                """, new
            {
                No = notrans, Tgl = tglRetur, Kp = Convert.ToString(orig.KODE_PELANGGAN) ?? "Tunai", Np = Convert.ToString(orig.NAMA_PELANGGAN) ?? "Tunai",
                Kd = prefik, Cb = settlement.Length > 20 ? settlement[..20] : settlement,
                KdKar = kodeKaryawan, NmKar = namaKaryawan, Ref = refNo, Per = periode, Tot = totalRetur, Gud = gudang
            }, tx);

            int ur = 1;
            int stockUpdatedCount = 0;
            foreach (var d in details)
            {
                await conn.ExecuteAsync("UPDATE BARANG SET STOK_MASUK = COALESCE(STOK_MASUK, 0) + @Qty WHERE TRIM(KODE_BARANG) = @Kb",
                    new { Qty = d.Qty, Kb = d.Kode }, tx);

                // TJUAL=0 so TRANS_JUAL_DETIL_RELASI does NOT subtract stock; TRANS_JUAL_DETIL_UPDATE_STOK recalculates STOK_AKHIR.
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, HRG_BELI, SATUAN, HRG_JUAL, QTY, DISKON, JML_RETUR, SUBTOTAL, JENIS, KODE_GUDANG, TGL_JUAL, TJUAL)
                    VALUES (@No, @Ur, @Kb, @Nb, @Hb, @Sat, @Hj, @Qty, 0, @Qty, @Sub, 0, @Gud, @Tgl, 0)
                    """, new { No = notrans, Ur = ur++, Kb = d.Kode, Nb = d.Nama, Hb = d.HrgBeli, Sat = d.Sat, Hj = d.HrgJual, Qty = d.Qty, Sub = d.HrgJual * d.Qty, Gud = gudang, Tgl = tglRetur }, tx);

                await conn.ExecuteAsync("""
                    UPDATE TRANS_JUAL_DETIL SET JML_RETUR = COALESCE(JML_RETUR, 0) + @Qty
                    WHERE TRIM(NOTRANS) = @Ref AND TRIM(KODE_BARANG) = @Kb
                    """, new { Qty = d.Qty, Ref = refNo, Kb = d.Kode }, tx);

                await UpdateGudangStockAsync(conn, tx, periode, gudang, d.Kode, d.Qty, 0);
                await InsertKartuStokAsync(conn, tx, periode, d.Kode, d.Nama, notrans, d.Qty, 0);
                stockUpdatedCount++;
            }

            decimal balanceAdjusted = 0m;
            if (origCreditUnpaid && settlement.Contains("Piutang", StringComparison.OrdinalIgnoreCase))
            {
                var unpaidTerms = (await conn.QueryAsync<dynamic>(
                    "SELECT SETORANKE, COALESCE(JMLBAYAR, 0) AS JMLBAYAR, COALESCE(JMLTERBAYAR, 0) AS JMLTERBAYAR, COALESCE(POTONGAN, 0) AS POTONGAN FROM TRANS_JUAL_CICILAN WHERE TRIM(NOTRANS) = @Ref AND COALESCE(TERBAYAR, 0) = 0 ORDER BY SETORANKE DESC",
                    new { Ref = refNo }, tx)).ToList();

                decimal remaining = totalRetur;
                foreach (var t in unpaidTerms)
                {
                    if (remaining <= 0m) break;
                    int ke = Convert.ToInt32(t.SETORANKE);
                    decimal tagihan = Convert.ToDecimal(t.JMLBAYAR);
                    decimal terbayar = Convert.ToDecimal(t.JMLTERBAYAR);
                    decimal pot = Convert.ToDecimal(t.POTONGAN);
                    decimal sisa = Math.Max(0m, tagihan - terbayar - pot);
                    if (sisa <= 0m) continue;

                    decimal apply = Math.Min(remaining, sisa);
                    decimal newPot = pot + apply;
                    bool lunas = (terbayar + newPot) >= tagihan;
                    await conn.ExecuteAsync(
                        "UPDATE TRANS_JUAL_CICILAN SET POTONGAN = @Pot, TERBAYAR = @Lunas, KETERANGAN = @Ket WHERE TRIM(NOTRANS) = @Ref AND SETORANKE = @Ke",
                        new { Pot = newPot, Lunas = lunas ? 1 : 0, Ket = $"[Retur {notrans}] {(req.Keterangan ?? "").Trim()}", Ref = refNo, Ke = ke }, tx);
                    remaining -= apply;
                    balanceAdjusted += apply;
                }

                var stillUnpaid = await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM TRANS_JUAL_CICILAN WHERE TRIM(NOTRANS) = @Ref AND COALESCE(TERBAYAR, 0) = 0",
                    new { Ref = refNo }, tx);
                if (stillUnpaid == 0 && unpaidTerms.Count > 0)
                    await conn.ExecuteAsync("UPDATE TRANS_JUAL SET STATUS_TERBAYAR = 1 WHERE TRIM(NOTRANS) = @Ref", new { Ref = refNo }, tx);
            }

            await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans,
                $"Retur Jual {notrans} (Ref {refNo}) Rp {totalRetur:N0} [{settlement}] {(req.Keterangan ?? "").Trim()}", "INSERT");

            return new
            {
                Notrans = notrans,
                NoRef = refNo,
                TotalRetur = totalRetur,
                ReturnNo = notrans,
                RefNo = refNo,
                TotalReturn = totalRetur,
                SettlementMethod = settlement,
                StockUpdatedCount = stockUpdatedCount,
                BalanceAdjusted = balanceAdjusted,
                Keterangan = req.Keterangan ?? string.Empty,
                Items = details.Select(d => new { KodeBarang = d.Kode, NamaBarang = d.Nama, Satuan = d.Sat, Qty = d.Qty, Harga = d.HrgJual, Subtotal = d.HrgJual * d.Qty }).ToList()
            };
        });
    }

    public async Task<object> PayReceivableAsync(string notrans, InstallmentPayRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (req.JmlBayar <= 0 && req.Potongan <= 0)
            throw new ArgumentException("Nominal pembayaran atau potongan harus lebih dari 0.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var no = notrans.Trim();
            var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 SETORANKE, COALESCE(JMLBAYAR, 0) AS JMLBAYAR, COALESCE(JMLTERBAYAR, 0) AS JMLTERBAYAR, COALESCE(POTONGAN, 0) AS POTONGAN, COALESCE(DENDA, 0) AS DENDA, COALESCE(TERBAYAR, 0) AS TERBAYAR, KETERANGAN FROM TRANS_JUAL_CICILAN WHERE TRIM(NOTRANS) = @No AND SETORANKE = @Ke",
                new { No = no, Ke = req.SetoranKe }, tx)
                ?? throw new KeyNotFoundException($"Jadwal cicilan ke-{req.SetoranKe} untuk nota '{no}' tidak ditemukan.");

            decimal tagihan = Convert.ToDecimal(row.JMLBAYAR ?? 0m);
            decimal prevBayar = Convert.ToDecimal(row.JMLTERBAYAR ?? 0m);
            decimal prevPot = Convert.ToDecimal(row.POTONGAN ?? 0m);
            decimal prevDenda = Convert.ToDecimal(row.DENDA ?? 0m);

            decimal newBayar = prevBayar + req.JmlBayar;
            decimal newPot = prevPot + req.Potongan;
            decimal newDenda = prevDenda + req.Denda;
            bool terminLunas = (newBayar + newPot) >= tagihan;
            DateTime tglBayar = (req.TglBayar ?? DateTime.Today).Date;

            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(req.CaraBayar)) metaParts.Add(req.CaraBayar.Trim());
            if (!string.IsNullOrWhiteSpace(req.KodeBank)) metaParts.Add(req.KodeBank.Trim());
            if (!string.IsNullOrWhiteSpace(req.NoRef)) metaParts.Add($"Ref:{req.NoRef.Trim()}");
            string prefix = metaParts.Count > 0 ? $"[{string.Join(" | ", metaParts)}] " : string.Empty;
            string ketFull = (prefix + (req.Keterangan ?? string.Empty).Trim()).Trim();
            if (ketFull.Length > 100) ketFull = ketFull[..100];

            await conn.ExecuteAsync("""
                UPDATE TRANS_JUAL_CICILAN
                SET JMLTERBAYAR = @NewBayar,
                    TERBAYAR = @Terbayar,
                    TGLBAYAR = @TglBayar,
                    POTONGAN = @NewPot,
                    DENDA = @NewDenda,
                    KETERANGAN = @Ket,
                    KODE_KARYAWAN = @KdKar,
                    NAMA_KARYAWAN = @NmKar
                WHERE TRIM(NOTRANS) = @No AND SETORANKE = @Ke
                """, new
            {
                NewBayar = newBayar,
                Terbayar = terminLunas ? 1 : 0,
                TglBayar = tglBayar,
                NewPot = newPot,
                NewDenda = newDenda,
                Ket = ketFull,
                KdKar = kodeKaryawan,
                NmKar = namaKaryawan,
                No = no,
                Ke = req.SetoranKe
            }, tx);

            var unpaid = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM TRANS_JUAL_CICILAN WHERE TRIM(NOTRANS) = @No AND COALESCE(TERBAYAR, 0) = 0",
                new { No = no }, tx);
            if (unpaid == 0)
                await conn.ExecuteAsync("UPDATE TRANS_JUAL SET STATUS_TERBAYAR = 1 WHERE TRIM(NOTRANS) = @No", new { No = no }, tx);

            var sisaPiutang = await conn.ExecuteScalarAsync<decimal?>(
                "SELECT COALESCE(SUM(CASE WHEN COALESCE(TERBAYAR, 0) = 1 THEN 0 ELSE CASE WHEN (COALESCE(JMLBAYAR, 0) - COALESCE(JMLTERBAYAR, 0) - COALESCE(POTONGAN, 0)) > 0 THEN (COALESCE(JMLBAYAR, 0) - COALESCE(JMLTERBAYAR, 0) - COALESCE(POTONGAN, 0)) ELSE 0 END END), 0) FROM TRANS_JUAL_CICILAN WHERE TRIM(NOTRANS) = @No",
                new { No = no }, tx) ?? 0m;

            decimal sisaTermin = terminLunas ? 0m : Math.Max(0m, tagihan - newBayar - newPot);
            await UserLogService.WriteAsync(conn, tx, kodeKaryawan, no,
                $"Bayar Cicilan #{req.SetoranKe} {no} Rp {req.JmlBayar:N0} ({req.CaraBayar ?? "Tunai"})", "UPDATE");

            return new
            {
                Notrans = no,
                req.SetoranKe,
                TerminLunas = terminLunas,
                Lunas = unpaid == 0,
                JmlTerbayar = newBayar,
                SisaTermin = sisaTermin,
                SisaPiutang = sisaPiutang,
                TglBayar = tglBayar.ToString("yyyy-MM-dd"),
                CaraBayar = string.IsNullOrWhiteSpace(req.CaraBayar) ? "Tunai" : req.CaraBayar.Trim()
            };
        });
    }

    public async Task<object> RedeemPointsAsync(PointOrGiftRedeemRequest req, string kodeKaryawan)
    {
        if (req.Items.Count == 0)
            throw new ArgumentException("Daftar barang penukaran poin tidak boleh kosong.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var kp = req.KodePelanggan.Trim();
            var pel = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 COALESCE(POIN, 0) AS POIN, COALESCE(STPOIN, 0) AS STPOIN, EXPIRED FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                new { Kp = kp }, tx)
                ?? throw new KeyNotFoundException($"Pelanggan '{kp}' tidak ditemukan.");
            if (Convert.ToInt32(pel.STPOIN ?? 0) != 1)
                throw new InvalidOperationException("Program poin untuk pelanggan ini tidak aktif.");
            DateTime? exp = pel.EXPIRED is null or DBNull ? null : Convert.ToDateTime(pel.EXPIRED).Date;
            if (exp.HasValue && exp.Value < DateTime.Today)
                throw new InvalidOperationException($"Keanggotaan member telah kadaluarsa pada {exp.Value:dd/MM/yyyy}.");

            int totalPoin = req.Items.Sum(x => x.PoinTukar * (int)x.Jml);
            int saldoPoin = Convert.ToInt32(pel.POIN ?? 0);
            if (saldoPoin < totalPoin)
                throw new InvalidOperationException($"Saldo poin tidak cukup (tersedia {saldoPoin}, dibutuhkan {totalPoin}).");

            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            var gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? "GD01" : req.KodeGudang.Trim();
            string notrans = $"TP{DateTime.Now:yyMMddHHmmss}";
            decimal totalNilai = req.Items.Sum(x => x.Nilai * x.Jml);

            await conn.ExecuteAsync("""
                INSERT INTO PELANGGAN_TUKAR_POIN (NOTRANS, KODE_PELANGGAN, TGL, JAM, KODE_KARYAWAN, TOTAL_NILAI, TOTAL_POIN, KETERANGAN)
                VALUES (@No, @Kp, CURRENT_DATE, CURRENT_TIME, @KdKar, @Nilai, @Poin, @Ket)
                """, new { No = notrans, Kp = kp, KdKar = kodeKaryawan, Nilai = totalNilai, Poin = totalPoin, Ket = req.Keterangan ?? "" }, tx);

            int ur = 1;
            foreach (var it in req.Items)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO PELANGGAN_TUKAR_POIN_DETIL (NOTRANS, URUT, KODE_BARANG, POIN_TUKAR, JML, NILAI, SUBTOTAL)
                    VALUES (@No, @Ur, @Kb, @Pt, @Jml, @Nil, @Sub)
                    """, new { No = notrans, Ur = ur++, Kb = it.KodeBarang.Trim(), Pt = it.PoinTukar, Jml = it.Jml, Nil = it.Nilai, Sub = it.Nilai * it.Jml }, tx);

                var nm = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(NAMA_BARANG) FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = it.KodeBarang.Trim() }, tx) ?? it.KodeBarang;
                await conn.ExecuteAsync("UPDATE BARANG SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Q, STOK_AKHIR = COALESCE(STOK_AWAL,0)+COALESCE(STOK_MASUK,0)-(COALESCE(STOK_KELUAR,0)+@Q)+COALESCE(STOK_OPNAME,0) WHERE TRIM(KODE_BARANG) = @K",
                    new { Q = it.Jml, K = it.KodeBarang.Trim() }, tx);
                await UpdateGudangStockAsync(conn, tx, periode, gudang, it.KodeBarang.Trim(), 0, it.Jml);
                await InsertKartuStokAsync(conn, tx, periode, it.KodeBarang.Trim(), nm, notrans, 0, it.Jml);
            }

            await conn.ExecuteAsync("UPDATE PELANGGAN SET POIN = COALESCE(POIN, 0) - @P WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                new { P = totalPoin, Kp = kp }, tx);
            await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans, $"Tukar Poin Pelanggan {kp} ({totalPoin} poin)", "Insert");

            return new { Notrans = notrans, TotalPoin = totalPoin, SisaPoin = saldoPoin - totalPoin };
        });
    }

    public async Task<object> GiveGiftAsync(PointOrGiftRedeemRequest req, string kodeKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            var gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? "GD01" : req.KodeGudang.Trim();
            string notrans = $"HD{DateTime.Now:yyMMddHHmmss}";
            decimal total = req.Items.Sum(x => x.Nilai * x.Jml);

            await conn.ExecuteAsync("""
                INSERT INTO PELANGGAN_HADIAH (NOTRANS, KODE_PELANGGAN, TGL, JAM, KODE_KARYAWAN, TOTAL, KETERANGAN)
                VALUES (@No, @Kp, CURRENT_DATE, CURRENT_TIME, @KdKar, @Tot, @Ket)
                """, new { No = notrans, Kp = req.KodePelanggan.Trim(), KdKar = kodeKaryawan, Tot = total, Ket = req.Keterangan ?? "" }, tx);

            int ur = 1;
            foreach (var it in req.Items)
            {
                await conn.ExecuteAsync("""
                    INSERT INTO PELANGGAN_HADIAH_DETIL (NOTRANS, URUT, KODE_BARANG, JML, NILAI, SUBTOTAL)
                    VALUES (@No, @Ur, @Kb, @Jml, @Nil, @Sub)
                    """, new { No = notrans, Ur = ur++, Kb = it.KodeBarang.Trim(), Jml = (int)it.Jml, Nil = it.Nilai, Sub = it.Nilai * it.Jml }, tx);

                var nm = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(NAMA_BARANG) FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = it.KodeBarang.Trim() }, tx) ?? it.KodeBarang;
                await conn.ExecuteAsync("UPDATE BARANG SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Q, STOK_AKHIR = COALESCE(STOK_AWAL,0)+COALESCE(STOK_MASUK,0)-(COALESCE(STOK_KELUAR,0)+@Q)+COALESCE(STOK_OPNAME,0) WHERE TRIM(KODE_BARANG) = @K",
                    new { Q = it.Jml, K = it.KodeBarang.Trim() }, tx);
                await UpdateGudangStockAsync(conn, tx, periode, gudang, it.KodeBarang.Trim(), 0, it.Jml);
                await InsertKartuStokAsync(conn, tx, periode, it.KodeBarang.Trim(), nm, notrans, 0, it.Jml);
            }
            await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans, $"Pemberian Hadiah Pelanggan {req.KodePelanggan.Trim()}", "Insert");
            return new { Notrans = notrans, Total = total };
        });
    }
}


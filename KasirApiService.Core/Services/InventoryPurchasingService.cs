using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;

namespace KasirApiService.Core.Services;

public sealed class InventoryPurchasingService
{
    private readonly IFirebirdDbFactory _db;

    public InventoryPurchasingService(IFirebirdDbFactory db) => _db = db;

    public async Task<object> CreatePurchaseAsync(CreatePurchaseRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (req.Items.Count == 0)
            throw new ArgumentException("Item pembelian tidak boleh kosong.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var seting = await conn.QueryFirstAsync<dynamic>(
                "SELECT FIRST 1 TRIM(PREFIK_BELI) AS PREFIK_BELI, TRIM(GUDANG_PEMBELIAN) AS GUDANG_PEMBELIAN, COALESCE(UPDATE_HRGBELI, 1) AS UPD_BELI FROM SETING",
                transaction: tx);
            string prefik = Convert.ToString(seting.PREFIK_BELI) ?? "PO";
            string gudang = string.IsNullOrWhiteSpace(req.KodeGudang)
                ? (Convert.ToString(seting.GUDANG_PEMBELIAN) ?? "GD01")
                : req.KodeGudang.Trim();

            var periode = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx)
                ?? DateTime.Now.ToString("yyyyMM");

            var namaPemasok = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(NAMA_PEMASOK) FROM PEMASOK WHERE TRIM(KODE_PEMASOK) = @Kp",
                new { Kp = req.KodePemasok.Trim() }, tx) ?? req.KodePemasok;

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_BELI_ID, 0) + 1 FROM RDB$DATABASE", transaction: tx);
            string notrans = $"{prefik}{DateTime.Now:yyMMdd}{nextTid:D6}";

            decimal totalBeli = req.Items.Sum(i => (i.HargaBeli * i.Qty) - i.Diskon) - req.Potongan + req.BiayaLain;
            int statusTerbayar = req.CaraBayar.Equals("Kredit", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            int statusBeli = req.IsOrderOnly ? 0 : 1;

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_BELI (
                    NOTRANS, KODE, NOFAKTUR, TGL_TRANS, KETERANGAN, KODE_PEMASOK, NAMA_PEMASOK,
                    CARA_BAYAR, KODE_KARYAWAN, NAMA_KARYAWAN, POTONGAN, BIAYA_LAIN,
                    STATUS_BELI, TERKIRIM, JML_CICILAN, TGL_JTH_TEMPO, TOTAL_KREDIT,
                    JML_BAYAR, STATUS_TERBAYAR, KODE_PERIODE
                ) VALUES (
                    @Notrans, @Kode, @NoFaktur, CURRENT_DATE, @Ket, @KdPem, @NmPem,
                    @CaraBayar, @KdKar, @NmKar, @Potongan, @BiayaLain,
                    @StatusBeli, @StatusBeli, @JmlCicilan, @TglJthTempo, @TotalKredit,
                    @JmlBayar, @StatusTerbayar, @Periode
                )
                """, new
            {
                Notrans = notrans,
                Kode = prefik,
                NoFaktur = req.NoFaktur ?? notrans,
                Ket = req.Keterangan,
                KdPem = req.KodePemasok.Trim(),
                NmPem = namaPemasok,
                req.CaraBayar,
                KdKar = kodeKaryawan,
                NmKar = namaKaryawan,
                req.Potongan,
                req.BiayaLain,
                StatusBeli = statusBeli,
                req.JmlCicilan,
                TglJthTempo = req.TglJatuhTempo?.Date,
                TotalKredit = statusTerbayar == 0 ? totalBeli : 0m,
                JmlBayar = req.JmlBayar > 0 ? req.JmlBayar : totalBeli,
                StatusTerbayar = statusTerbayar,
                Periode = periode
            }, tx);

            int urutan = 1;
            foreach (var item in req.Items)
            {
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, TRIM(SATUAN) AS SATUAN FROM BARANG WHERE TRIM(KODE_BARANG) = @Kd",
                    new { Kd = item.KodeBarang.Trim() }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{item.KodeBarang}' tidak ditemukan.");

                string nmBrg = Convert.ToString(brg.NAMA_BARANG) ?? item.KodeBarang;
                string sat = Convert.ToString(brg.SATUAN) ?? "PCS";
                decimal subtotal = (item.HargaBeli * item.Qty) - item.Diskon;

                if (!req.IsOrderOnly)
                {
                    await conn.ExecuteAsync("""
                        UPDATE BARANG
                        SET STOK_MASUK = COALESCE(STOK_MASUK, 0) + @Qty,
                            HRG_BELI = CASE WHEN @UpdBeli = 1 THEN @HrgBeli ELSE HRG_BELI END,
                            TGL_BELI_AKHIR = CURRENT_DATE,
                            STATUS_TRANS = 1
                        WHERE TRIM(KODE_BARANG) = @Kd
                        """, new { Qty = item.Qty, UpdBeli = Convert.ToInt32(seting.UPD_BELI), HrgBeli = item.HargaBeli, Kd = item.KodeBarang.Trim() }, tx);
                }

                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_BELI_DETIL (
                        NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, SATUAN, HRG_BELI, HRG_JUAL,
                        QTY, SATUAN_BELI, HRG_BELI2, QTY_BELI, DISKON, JML_RETUR, SUBTOTAL, KONVERSI
                    ) VALUES (
                        @Notrans, @Urutan, @Kd, @Nm, @Sat, @HrgBeli, @HrgJual,
                        @Qty, @Sat, @HrgBeli, @Qty, @Diskon, 0, @Subtotal, 1
                    )
                    """, new
                {
                    Notrans = notrans,
                    Urutan = urutan++,
                    Kd = item.KodeBarang.Trim(),
                    Nm = nmBrg,
                    Sat = sat,
                    HrgBeli = item.HargaBeli,
                    HrgJual = item.HargaJual ?? 0m,
                    Qty = item.Qty,
                    Diskon = item.Diskon,
                    Subtotal = subtotal
                }, tx);

                if (!req.IsOrderOnly)
                {
                    await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, item.KodeBarang.Trim(), item.Qty, 0);
                    await PosService.InsertKartuStokAsync(conn, tx, periode, item.KodeBarang.Trim(), nmBrg, notrans, item.Qty, 0);
                }
            }

            if (statusTerbayar == 0 && req.JmlCicilan > 0 && !req.IsOrderOnly)
            {
                decimal per = Math.Round(totalBeli / req.JmlCicilan, 2);
                var baseDate = req.TglJatuhTempo ?? DateTime.Today.AddMonths(1);
                for (int i = 1; i <= req.JmlCicilan; i++)
                {
                    await conn.ExecuteAsync("""
                        INSERT INTO TRANS_BELI_CICILAN (NOTRANS, SETORANKE, TGLSETOR, JMLBAYAR, JMLTERBAYAR, TERBAYAR, KODE_KARYAWAN, NAMA_KARYAWAN)
                        VALUES (@No, @Ke, @Tgl, @Jml, 0, 0, @KdKar, @NmKar)
                        """, new { No = notrans, Ke = i, Tgl = baseDate.AddMonths(i - 1).Date, Jml = per, KdKar = kodeKaryawan, NmKar = namaKaryawan }, tx);
                }
            }

            return new { Notrans = notrans, TotalBeli = totalBeli, ItemCount = req.Items.Count, Gudang = gudang, IsOrderOnly = req.IsOrderOnly };
        });
    }

    public async Task<object> ReceiveOrderAsync(string notrans, string? kodeGudang, string kodeKaryawan, string namaKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var po = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N", new { N = notrans.Trim() }, tx)
                ?? throw new KeyNotFoundException($"PO '{notrans}' tidak ditemukan.");
            if (Convert.ToInt32(po.TERKIRIM ?? 0) == 1)
                throw new ArgumentException($"PO '{notrans}' sudah diterima.");

            var gudang = string.IsNullOrWhiteSpace(kodeGudang)
                ? (await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(GUDANG_PEMBELIAN) FROM SETING", transaction: tx) ?? "GD01")
                : kodeGudang.Trim();
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            var details = await conn.QueryAsync<dynamic>("SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N", new { N = notrans.Trim() }, tx);
            foreach (var d in details)
            {
                string kb = ((string)d.KODE_BARANG).Trim();
                string nm = Convert.ToString(d.NAMA_BARANG) ?? kb;
                decimal qty = Convert.ToDecimal(d.QTY);

                await conn.ExecuteAsync("""
                    UPDATE BARANG
                    SET STOK_MASUK = COALESCE(STOK_MASUK, 0) + @Qty,
                        STOK_AKHIR = COALESCE(STOK_AWAL, 0) + (COALESCE(STOK_MASUK, 0) + @Qty) - COALESCE(STOK_KELUAR, 0) + COALESCE(STOK_OPNAME, 0),
                        TGL_BELI_AKHIR = CURRENT_DATE,
                        STATUS_TRANS = 1
                    WHERE TRIM(KODE_BARANG) = @Kd
                    """, new { Qty = qty, Kd = kb }, tx);

                await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, kb, qty, 0);
                await PosService.InsertKartuStokAsync(conn, tx, periode, kb, nm, notrans.Trim(), qty, 0);
            }

            await conn.ExecuteAsync("""
                UPDATE TRANS_BELI SET STATUS_BELI = 1, TERKIRIM = 1, KODE_PENERIMA = @KdKar, NAMA_PENERIMA = @NmKar, TGL_TERIMA_PO = CURRENT_DATE
                WHERE TRIM(NOTRANS) = @N
                """, new { KdKar = kodeKaryawan, NmKar = namaKaryawan, N = notrans.Trim() }, tx);

            return new { Notrans = notrans.Trim(), Received = true, Gudang = gudang };
        });
    }

    public async Task<object> PayPayableAsync(string notrans, InstallmentPayRequest req, string kodeKaryawan, string namaKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("""
                UPDATE TRANS_BELI_CICILAN
                SET JMLTERBAYAR = COALESCE(JMLTERBAYAR, 0) + @Bayar,
                    TERBAYAR = 1, TGLBAYAR = CURRENT_DATE, POTONGAN = @Pot, DENDA = @Denda,
                    KETERANGAN = @Ket, KODE_KARYAWAN = @KdKar, NAMA_KARYAWAN = @NmKar
                WHERE TRIM(NOTRANS) = @No AND SETORANKE = @Ke
                """, new { Bayar = req.JmlBayar, Pot = req.Potongan, Denda = req.Denda, Ket = req.Keterangan ?? "", KdKar = kodeKaryawan, NmKar = namaKaryawan, No = notrans.Trim(), Ke = req.SetoranKe }, tx);

            var unpaid = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM TRANS_BELI_CICILAN WHERE TRIM(NOTRANS) = @No AND COALESCE(TERBAYAR, 0) = 0", new { No = notrans.Trim() }, tx);
            if (unpaid == 0)
                await conn.ExecuteAsync("UPDATE TRANS_BELI SET STATUS_TERBAYAR = 1 WHERE TRIM(NOTRANS) = @No", new { No = notrans.Trim() }, tx);

            return new { Notrans = notrans.Trim(), req.SetoranKe, Lunas = unpaid == 0 };
        });
    }

    public async Task<object> CreatePurchaseReturnAsync(PurchaseReturnRequest req, string kodeKaryawan, string namaKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var orig = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N", new { N = req.NoRefPembelian.Trim() }, tx)
                ?? throw new KeyNotFoundException($"Pembelian '{req.NoRefPembelian}' tidak ditemukan.");
            var seting = await conn.QueryFirstAsync<dynamic>("SELECT FIRST 1 TRIM(PREFIK_RETUR_BELI) AS PREFIK, TRIM(GUDANG_PEMBELIAN) AS GUDANG FROM SETING", transaction: tx);
            string prefik = Convert.ToString(seting.PREFIK) ?? "PR";
            string gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? (Convert.ToString(seting.GUDANG) ?? "GD01") : req.KodeGudang.Trim();
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_BELI_ID, 0) + 1 FROM RDB$DATABASE", transaction: tx);
            string notrans = $"{prefik}{DateTime.Now:yyMMdd}{nextTid:D6}";

            decimal total = 0m;
            var items = new List<(string Kd, string Nm, string Sat, decimal Hb, decimal Qty)>();
            foreach (var it in req.Items)
            {
                var d = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N AND TRIM(KODE_BARANG) = @K",
                    new { N = req.NoRefPembelian.Trim(), K = it.KodeBarang.Trim() }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{it.KodeBarang}' tidak ditemukan di faktur '{req.NoRefPembelian}'.");
                decimal hb = Convert.ToDecimal(d.HRG_BELI);
                total += hb * it.Qty;
                items.Add((it.KodeBarang.Trim(), Convert.ToString(d.NAMA_BARANG) ?? it.KodeBarang, Convert.ToString(d.SATUAN) ?? "PCS", hb, it.Qty));
            }

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_BELI (NOTRANS, KODE, TGL_TRANS, KETERANGAN, KODE_PEMASOK, NAMA_PEMASOK, CARA_BAYAR, KODE_KARYAWAN, NAMA_KARYAWAN, STATUS_BELI, TERKIRIM, JML_BAYAR, STATUS_TERBAYAR, NOREF, KODE_PERIODE)
                VALUES (@No, @Kd, CURRENT_DATE, @Ket, @Kp, @Np, 'Tunai', @KdKar, @NmKar, 1, 1, @Tot, 1, @Ref, @Per)
                """, new { No = notrans, Kd = prefik, Ket = req.Keterangan ?? "", Kp = Convert.ToString(orig.KODE_PEMASOK), Np = Convert.ToString(orig.NAMA_PEMASOK), KdKar = kodeKaryawan, NmKar = namaKaryawan, Tot = total, Ref = req.NoRefPembelian.Trim(), Per = periode }, tx);

            int ur = 1;
            foreach (var it in items)
            {
                await conn.ExecuteAsync("UPDATE BARANG SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Q WHERE TRIM(KODE_BARANG) = @K", new { Q = it.Qty, K = it.Kd }, tx);
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_BELI_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, SATUAN, HRG_BELI, QTY, JML_RETUR, SUBTOTAL, KONVERSI)
                    VALUES (@No, @Ur, @Kd, @Nm, @Sat, @Hb, @Qty, @Qty, @Sub, 1)
                    """, new { No = notrans, Ur = ur++, Kd = it.Kd, Nm = it.Nm, Sat = it.Sat, Hb = it.Hb, Qty = it.Qty, Sub = it.Hb * it.Qty }, tx);
                await conn.ExecuteAsync("UPDATE TRANS_BELI_DETIL SET JML_RETUR = COALESCE(JML_RETUR, 0) + @Q WHERE TRIM(NOTRANS) = @Ref AND TRIM(KODE_BARANG) = @K",
                    new { Q = it.Qty, Ref = req.NoRefPembelian.Trim(), K = it.Kd }, tx);
                await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, it.Kd, 0, it.Qty);
                await PosService.InsertKartuStokAsync(conn, tx, periode, it.Kd, it.Nm, notrans, 0, it.Qty);
            }

            return new { Notrans = notrans, TotalRetur = total };
        });
    }

    public async Task<object> MutateWarehouseAsync(WarehouseMutationRequest req, string usrId)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            string kode = $"MG{DateTime.Now:yyMMddHHmmss}";
            await conn.ExecuteAsync("INSERT INTO MUTASI_STOK (KODE_MUTASI, TGL_MUTASI, MUSER, GUDANG_ASAL, GUDANG_TUJUAN) VALUES (@K, CURRENT_DATE, @U, @A, @T)",
                new { K = kode, U = usrId, A = req.GudangAsal.Trim(), T = req.GudangTujuan.Trim() }, tx);

            foreach (var it in req.Items)
            {
                await conn.ExecuteAsync("INSERT INTO MUTASI_STOK_DETIL (KODE_MUTASI, KODE_BARANG, JML_MUTASI) VALUES (@K, @B, @J)",
                    new { K = kode, B = it.KodeBarang.Trim(), J = it.Qty }, tx);
                await PosService.UpdateGudangStockAsync(conn, tx, periode, req.GudangAsal.Trim(), it.KodeBarang.Trim(), 0, it.Qty);
                await PosService.UpdateGudangStockAsync(conn, tx, periode, req.GudangTujuan.Trim(), it.KodeBarang.Trim(), it.Qty, 0);
            }
            return new { KodeMutasi = kode, ItemCount = req.Items.Count };
        });
    }

    public async Task<object> CreateBranchMutationAsync(BranchMutationRequest req, string usrId, string kodeKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            string kode = $"MC{DateTime.Now:yyMMddHHmmss}";
            await conn.ExecuteAsync("""
                INSERT INTO MUTASI_CABANG (KODE_MUTASI, TGL_MUTASI, MUSER, KODE_KARYAWAN, JENIS, KODE_GUDANG, CABANG_ASAL, CABANG_TUJUAN, STATUS, CATATAN, KODE_REFERENSI)
                VALUES (@K, CURRENT_DATE, @U, @Kar, @Jns, @Gud, @Asal, @Tuj, 'Selesai', @Cat, @Ref)
                """, new { K = kode, U = usrId, Kar = kodeKaryawan, Jns = req.Jenis, Gud = req.KodeGudang.Trim(), Asal = req.CabangAsal, Tuj = req.CabangTujuan, Cat = req.Catatan ?? "", Ref = req.KodeReferensi ?? "" }, tx);

            int row = 1;
            bool isKeluar = req.Jenis.Equals("Mutasi Keluar", StringComparison.OrdinalIgnoreCase);
            foreach (var it in req.Items)
            {
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, TRIM(SATUAN) AS SATUAN, HRG_BELI, MARGIN, HRG_JUAL FROM BARANG WHERE TRIM(KODE_BARANG) = @K",
                    new { K = it.KodeBarang.Trim() }, tx) ?? throw new KeyNotFoundException($"Barang '{it.KodeBarang}' tidak ditemukan.");
                string nm = Convert.ToString(brg.NAMA_BARANG) ?? it.KodeBarang;
                // Trigger MUTASI_CABANG_DETIL_RELASI updates BARANG.STOK_KELUAR/MASUK & STOK_AKHIR automatically.
                await conn.ExecuteAsync("""
                    INSERT INTO MUTASI_CABANG_DETIL (TROW, KODE_MUTASI, KODE_BARANG, NAMA_BARANG, SATUAN, HRG_BELI, MARGIN, HRG_JUAL, JML_MUTASI, JENIS)
                    VALUES (@Row, @K, @B, @Nm, @Sat, @Hb, @Mrg, @Hj, @Jml, @Jns)
                    """, new { Row = row++, K = kode, B = it.KodeBarang.Trim(), Nm = nm, Sat = Convert.ToString(brg.SATUAN) ?? "PCS", Hb = Convert.ToDecimal(brg.HRG_BELI ?? 0), Mrg = Convert.ToDecimal(brg.MARGIN ?? 0), Hj = Convert.ToDecimal(brg.HRG_JUAL ?? 0), Jml = it.Qty, Jns = req.Jenis }, tx);

                await PosService.UpdateGudangStockAsync(conn, tx, periode, req.KodeGudang.Trim(), it.KodeBarang.Trim(), isKeluar ? 0 : it.Qty, isKeluar ? it.Qty : 0);
                await PosService.InsertKartuStokAsync(conn, tx, periode, it.KodeBarang.Trim(), nm, kode, isKeluar ? 0 : it.Qty, isKeluar ? it.Qty : 0);
            }
            return new { KodeMutasi = kode, req.Jenis, ItemCount = req.Items.Count };
        });
    }

    public async Task<object> CreateStockAdjustmentAsync(StockAdjustmentRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (req.Items.Count == 0)
            throw new ArgumentException("Daftar penyesuaian stok kosong.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var seting = await conn.QueryFirstAsync<dynamic>(
                "SELECT FIRST 1 TRIM(PREFIK_PENYESUAIAN) AS PREFIK, TRIM(GUDANG_PENJUALAN) AS GUDANG FROM SETING",
                transaction: tx);
            string prefik = Convert.ToString(seting.PREFIK) ?? "PS";
            string gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? (Convert.ToString(seting.GUDANG) ?? "GD01") : req.KodeGudang.Trim();
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx)
                ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PENYESUAIAN_STOK_ID, 0) + 1 FROM RDB$DATABASE", transaction: tx);
            string notrans = $"{prefik}{DateTime.Now:yyMMdd}{nextTid:D6}";

            await conn.ExecuteAsync("""
                INSERT INTO PENYESUAIAN_STOK (KODE, NOTRANS, TGL_TRANS, KODE_KARYAWAN, NAMA_KARYAWAN, KETERANGAN, KODE_PERIODE)
                VALUES (@Kode, @Notrans, CURRENT_DATE, @KdKar, @NmKar, @Ket, @Periode)
                """, new { Kode = prefik, Notrans = notrans, KdKar = kodeKaryawan, NmKar = namaKaryawan, Ket = req.Keterangan, Periode = periode }, tx);

            int urutan = 1;
            foreach (var item in req.Items)
            {
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR, COALESCE(HPP, 0) AS HPP FROM BARANG WHERE TRIM(KODE_BARANG) = @Kd",
                    new { Kd = item.KodeBarang.Trim() }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{item.KodeBarang}' tidak ditemukan.");

                decimal stokAsli = Convert.ToDecimal(brg.STOK_AKHIR);
                decimal diff = item.StokFisik - stokAsli;
                decimal masuk = diff > 0 ? diff : 0m;
                decimal keluar = diff < 0 ? Math.Abs(diff) : 0m;
                string nmBrg = Convert.ToString(brg.NAMA_BARANG) ?? item.KodeBarang;

                await conn.ExecuteAsync("""
                    INSERT INTO PENYESUAIAN_STOK_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, STOK_ASLI, STOK_MASUK, STOK_KELUAR, HPP)
                    VALUES (@Notrans, @Urutan, @Kd, @Nm, @Asli, @Masuk, @Keluar, @Hpp)
                    """, new { Notrans = notrans, Urutan = urutan++, Kd = item.KodeBarang.Trim(), Nm = nmBrg, Asli = stokAsli, Masuk = masuk, Keluar = keluar, Hpp = Convert.ToDecimal(brg.HPP) }, tx);

                await conn.ExecuteAsync("""
                    UPDATE BARANG
                    SET STOK_OPNAME = COALESCE(STOK_OPNAME, 0) + @Diff,
                        STOK_AKHIR = COALESCE(STOK_AWAL, 0) + COALESCE(STOK_MASUK, 0) - COALESCE(STOK_KELUAR, 0) + (COALESCE(STOK_OPNAME, 0) + @Diff),
                        STOK_FISIK = @Fisik,
                        TGLOPNAME_AKHIR = CURRENT_DATE
                    WHERE TRIM(KODE_BARANG) = @Kd
                    """, new { Diff = diff, Fisik = item.StokFisik, Kd = item.KodeBarang.Trim() }, tx);

                await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, item.KodeBarang.Trim(), masuk, keluar);
                await PosService.InsertKartuStokAsync(conn, tx, periode, item.KodeBarang.Trim(), nmBrg, notrans, masuk, keluar);
            }

            return new { Notrans = notrans, AdjustedItems = req.Items.Count };
        });
    }

    public async Task ClosePeriodAsync(string kodePeriode, string kodeKaryawan)
    {
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync(
                "EXECUTE PROCEDURE PROC_INSERT_STOK(@P, @K)",
                new { P = kodePeriode, K = kodeKaryawan }, tx);
        });
    }

    public async Task RecalculateKartuStokAsync()
    {
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("EXECUTE PROCEDURE PROC_UPDATE_KARTUSTOK", transaction: tx);
        });
    }
}


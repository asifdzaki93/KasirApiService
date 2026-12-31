using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;

namespace KasirApiService.Core.Services;

public sealed class InventoryPurchasingService
{
    private readonly IFirebirdDbFactory _db;

    public InventoryPurchasingService(IFirebirdDbFactory db) => _db = db;

    private static string PickNonEmpty(string fallback, params string?[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c)) return c.Trim();
        return fallback;
    }

    private static DateTime ComputeInstallmentDate(DateTime baseDate, string? jenisCicilan, int stepIndex)
    {
        var j = (jenisCicilan ?? "Bulanan").Trim().ToLowerInvariant();
        return j switch
        {
            "harian" => baseDate.AddDays(stepIndex - 1).Date,
            "mingguan" => baseDate.AddDays((stepIndex - 1) * 7).Date,
            _ => baseDate.AddMonths(stepIndex - 1).Date
        };
    }

    private static async Task InsertPurchaseInstallmentsAsync(
        System.Data.IDbConnection conn,
        System.Data.IDbTransaction tx,
        string notrans,
        decimal totalKredit,
        int jmlCicilan,
        string? jenisCicilan,
        DateTime? tglJatuhTempo,
        string kdKar,
        string nmKar)
    {
        int count = Math.Clamp(jmlCicilan, 1, 36);
        decimal per = Math.Floor(totalKredit / count);
        decimal remainder = totalKredit - (per * count);
        var baseDate = (tglJatuhTempo ?? DateTime.Today.AddDays(30)).Date;
        for (int i = 1; i <= count; i++)
        {
            decimal amount = i == count ? per + remainder : per;
            await conn.ExecuteAsync("""
                INSERT INTO TRANS_BELI_CICILAN (NOTRANS, SETORANKE, TGLSETOR, JMLBAYAR, JMLTERBAYAR, TERBAYAR, KODE_KARYAWAN, NAMA_KARYAWAN)
                VALUES (@No, @Ke, @Tgl, @Jml, 0, 0, @KdKar, @NmKar)
                """, new { No = notrans, Ke = i, Tgl = ComputeInstallmentDate(baseDate, jenisCicilan, i), Jml = amount, KdKar = kdKar, NmKar = nmKar }, tx);
        }
    }

    public async Task<object> CreatePurchaseAsync(CreatePurchaseRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (req.Items.Count == 0)
            throw new ArgumentException("Item pembelian tidak boleh kosong.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var seting = await conn.QueryFirstAsync<dynamic>(
                "SELECT FIRST 1 TRIM(PREFIK_BELI) AS PREFIK_BELI, TRIM(GUDANG_PEMBELIAN) AS GUDANG_PEMBELIAN, COALESCE(UPDATE_HRGBELI, 1) AS UPD_BELI, COALESCE(UPDATE_HRGJUAL, 0) AS UPD_JUAL FROM SETING",
                transaction: tx);
            string prefik = PickNonEmpty("PO", Convert.ToString(seting.PREFIK_BELI));
            string gudang = PickNonEmpty("GD01", req.KodeGudang, Convert.ToString(seting.GUDANG_PEMBELIAN));

            var periode = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx)
                ?? DateTime.Now.ToString("yyyyMM");

            var namaPemasok = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(NAMA_PEMASOK) FROM PEMASOK WHERE TRIM(KODE_PEMASOK) = @Kp",
                new { Kp = req.KodePemasok.Trim() }, tx) ?? req.KodePemasok;

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_BELI_ID, 1) FROM RDB$DATABASE", transaction: tx);
            string notrans = $"{prefik}{DateTime.Now:yyMMdd}{nextTid:D6}";

            decimal itemsTotal = req.Items.Sum(i => (i.HargaBeli * i.Qty) - i.Diskon);
            decimal baseTotal = Math.Max(0m, itemsTotal - req.Potongan + req.BiayaLain);
            decimal biayaAdmin = req.BiayaAdmin > 0m
                ? req.BiayaAdmin
                : (req.BiayaAdminPersen > 0m ? Math.Round(baseTotal * req.BiayaAdminPersen / 100m, 0) : 0m);
            decimal totalBeli = Math.Max(0m, baseTotal + biayaAdmin);

            string caraBayar = string.IsNullOrWhiteSpace(req.CaraBayar) ? "Tunai" : req.CaraBayar.Trim();
            bool isKredit = caraBayar.Equals("Kredit", StringComparison.OrdinalIgnoreCase);
            bool isGiro = caraBayar.Equals("Giro", StringComparison.OrdinalIgnoreCase);

            if (isGiro && !req.IsOrderOnly)
            {
                if (string.IsNullOrWhiteSpace(req.NoBg))
                    throw new ArgumentException("Nomor Bilyet Giro wajib diisi untuk cara bayar Giro.");
                if (req.JmlBg <= 0m)
                    throw new ArgumentException("Nominal Bilyet Giro harus lebih dari 0.");
            }

            int statusBeli = req.IsOrderOnly ? 0 : 1;
            decimal jmlBayarEfektif;
            decimal jmlBgEfektif = 0m;
            decimal totalKredit;
            int statusTerbayar;
            string jenisCicilan = string.IsNullOrWhiteSpace(req.JenisCicilan) ? "Bulanan" : req.JenisCicilan.Trim();
            int jmlCicilanEfektif = isKredit ? Math.Max(1, req.JmlCicilan) : 0;

            if (isKredit)
            {
                jmlBayarEfektif = Math.Max(0m, req.JmlBayar);
                totalKredit = Math.Max(0m, totalBeli - jmlBayarEfektif);
                statusTerbayar = totalKredit <= 0m ? 1 : 0;
            }
            else if (isGiro)
            {
                jmlBayarEfektif = Math.Max(0m, req.JmlBayar);
                jmlBgEfektif = Math.Max(0m, req.JmlBg);
                totalKredit = Math.Max(0m, totalBeli - jmlBayarEfektif - jmlBgEfektif);
                statusTerbayar = totalKredit <= 0m ? 1 : 0;
                if (totalKredit > 0m) jmlCicilanEfektif = Math.Max(1, req.JmlCicilan);
            }
            else
            {
                jmlBayarEfektif = req.JmlBayar > 0m ? req.JmlBayar : totalBeli;
                totalKredit = 0m;
                statusTerbayar = 1;
            }

            string noRefBayar = req.NoRef?.Trim() ?? string.Empty;
            string noBg = isGiro ? (req.NoBg?.Trim() ?? string.Empty) : string.Empty;
            DateTime? tglBg = isGiro ? (req.TglBg?.Date ?? DateTime.Today.AddDays(30)) : null;

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_BELI (
                    NOTRANS, KODE, NOFAKTUR, TGL_TRANS, KETERANGAN, KODE_PEMASOK, NAMA_PEMASOK,
                    CARA_BAYAR, KODE_KARYAWAN, NAMA_KARYAWAN, POTONGAN, BIAYA_LAIN,
                    BIAYA_ADMIN_PERSEN, BIAYA_ADMIN, NOREF,
                    NOBG, JMLBG, TGLBG,
                    STATUS_BELI, TERKIRIM, JNS_CICILAN, JML_CICILAN, TGL_JTH_TEMPO, TOTAL_KREDIT,
                    JML_BAYAR, STATUS_TERBAYAR, KODE_PERIODE
                ) VALUES (
                    @Notrans, @Kode, @NoFaktur, CURRENT_DATE, @Ket, @KdPem, @NmPem,
                    @CaraBayar, @KdKar, @NmKar, @Potongan, @BiayaLain,
                    @BiayaAdminPersen, @BiayaAdmin, @NoRef,
                    @NoBg, @JmlBg, @TglBg,
                    @StatusBeli, @StatusBeli, @JnsCicilan, @JmlCicilan, @TglJthTempo, @TotalKredit,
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
                CaraBayar = caraBayar,
                KdKar = kodeKaryawan,
                NmKar = namaKaryawan,
                req.Potongan,
                req.BiayaLain,
                BiayaAdminPersen = req.BiayaAdminPersen,
                BiayaAdmin = biayaAdmin,
                NoRef = noRefBayar,
                NoBg = noBg,
                JmlBg = jmlBgEfektif,
                TglBg = tglBg,
                StatusBeli = statusBeli,
                JnsCicilan = isKredit || (isGiro && totalKredit > 0m) ? jenisCicilan : "",
                JmlCicilan = jmlCicilanEfektif,
                TglJthTempo = (isKredit || (isGiro && totalKredit > 0m)) ? req.TglJatuhTempo?.Date : null,
                TotalKredit = totalKredit,
                JmlBayar = jmlBayarEfektif,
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
                            HRG_JUAL = CASE WHEN @UpdJual = 1 AND @HrgJual > 0 THEN @HrgJual ELSE HRG_JUAL END,
                            "EXP" = CASE WHEN @HasExp = 1 THEN CAST(@ExpDate AS DATE) ELSE "EXP" END,
                            TGL_BELI_AKHIR = CURRENT_DATE,
                            STATUS_TRANS = 1
                        WHERE TRIM(KODE_BARANG) = @Kd
                        """, new
                    {
                        Qty = item.Qty,
                        UpdBeli = Convert.ToInt32(seting.UPD_BELI),
                        UpdJual = Convert.ToInt32(seting.UPD_JUAL),
                        HrgBeli = item.HargaBeli,
                        HrgJual = item.HargaJual ?? 0m,
                        HasExp = item.ExpDate.HasValue ? 1 : 0,
                        ExpDate = item.ExpDate?.Date,
                        Kd = item.KodeBarang.Trim()
                    }, tx);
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

            if (isGiro && !req.IsOrderOnly && !string.IsNullOrWhiteSpace(noBg) && jmlBgEfektif > 0m)
            {
                var bgKet = $"Pembelian {notrans} - {namaPemasok}" + (string.IsNullOrWhiteSpace(req.KodeBank) ? "" : $" ({req.KodeBank.Trim()})");
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_BG (NO_BG, JML_BG, TGL_PROSES, JATUH_TEMPO, NOREF, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN)
                    VALUES (@Bg, @Jml, CURRENT_DATE, @Jt, @Ref, @Ket, @KdKar, @NmKar)
                    """, new { Bg = noBg, Jml = jmlBgEfektif, Jt = tglBg!.Value, Ref = notrans, Ket = bgKet, KdKar = kodeKaryawan, NmKar = namaKaryawan }, tx);
            }

            if (statusTerbayar == 0 && totalKredit > 0m && !req.IsOrderOnly)
            {
                await InsertPurchaseInstallmentsAsync(conn, tx, notrans, totalKredit, jmlCicilanEfektif, jenisCicilan, req.TglJatuhTempo, kodeKaryawan, namaKaryawan);
            }

            return new { Notrans = notrans, TotalBeli = totalBeli, ItemCount = req.Items.Count, Gudang = gudang, IsOrderOnly = req.IsOrderOnly, CaraBayar = caraBayar, StatusTerbayar = statusTerbayar };
        });
    }

    public async Task<object> ReceiveOrderAsync(
        string notrans,
        string? kodeGudang,
        string kodeKaryawan,
        string namaKaryawan,
        ReceiveOrderRequest? req = null)
    {
        string no = notrans.Trim();
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var po = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N",
                new { N = no }, tx)
                ?? throw new KeyNotFoundException($"PO '{no}' tidak ditemukan.");

            int stBeli = po.STATUS_BELI is null or DBNull ? 0 : Convert.ToInt32(po.STATUS_BELI);
            int terkirim = po.TERKIRIM is null or DBNull ? 0 : Convert.ToInt32(po.TERKIRIM);
            if (stBeli == 1 || terkirim == 1)
                throw new ArgumentException($"PO '{no}' sudah diterima.");

            var seting = await conn.QueryFirstAsync<dynamic>(
                "SELECT FIRST 1 TRIM(GUDANG_PEMBELIAN) AS GUDANG_PEMBELIAN, COALESCE(UPDATE_HRGBELI, 1) AS UPD_BELI, COALESCE(UPDATE_HRGJUAL, 0) AS UPD_JUAL FROM SETING",
                transaction: tx);
            var gudang = PickNonEmpty("GD01", req?.KodeGudang, kodeGudang, Convert.ToString(seting.GUDANG_PEMBELIAN));
            int updBeli = Convert.ToInt32(seting.UPD_BELI);
            int updJual = Convert.ToInt32(seting.UPD_JUAL);

            var periode = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx)
                ?? DateTime.Now.ToString("yyyyMM");

            var poDetails = (await conn.QueryAsync<dynamic>(
                "SELECT * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N ORDER BY URUTAN",
                new { N = no }, tx)).ToList();

            bool replaceItems = req?.Items is not null;
            List<PurchaseItemRequest> realizedItems;
            if (replaceItems)
            {
                realizedItems = req!.Items!.Where(i => i.Qty > 0).ToList();
                if (realizedItems.Count == 0)
                    throw new ArgumentException("Minimal 1 item dengan Qty > 0 harus diterima.");
            }
            else
            {
                realizedItems = poDetails.Select(d => new PurchaseItemRequest
                {
                    KodeBarang = Convert.ToString(d.KODE_BARANG)?.Trim() ?? string.Empty,
                    Qty = d.QTY is null or DBNull ? 0m : Convert.ToDecimal(d.QTY),
                    HargaBeli = d.HRG_BELI is null or DBNull ? 0m : Convert.ToDecimal(d.HRG_BELI),
                    HargaJual = d.HRG_JUAL is null or DBNull ? 0m : Convert.ToDecimal(d.HRG_JUAL),
                    Diskon = d.DISKON is null or DBNull ? 0m : Convert.ToDecimal(d.DISKON)
                }).Where(i => !string.IsNullOrWhiteSpace(i.KodeBarang) && i.Qty > 0).ToList();
            }

            // Bandingkan PO awal vs realisasi penerimaan untuk catatan audit
            var diffs = new List<string>();
            if (replaceItems)
            {
                var origMap = new Dictionary<string, (decimal Qty, decimal Hrg)>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in poDetails)
                {
                    string k = Convert.ToString(d.KODE_BARANG)?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(k)) continue;
                    decimal q = d.QTY is null or DBNull ? 0m : Convert.ToDecimal(d.QTY);
                    decimal h = d.HRG_BELI is null or DBNull ? 0m : Convert.ToDecimal(d.HRG_BELI);
                    origMap.TryGetValue(k, out var cur);
                    origMap[k] = (cur.Qty + q, h > 0 ? h : cur.Hrg);
                }

                var newMap = new Dictionary<string, (decimal Qty, decimal Hrg)>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in realizedItems)
                {
                    string k = it.KodeBarang.Trim();
                    newMap.TryGetValue(k, out var cur);
                    newMap[k] = (cur.Qty + it.Qty, it.HargaBeli > 0 ? it.HargaBeli : cur.Hrg);
                }

                foreach (var (k, orig) in origMap)
                {
                    if (!newMap.TryGetValue(k, out var nw))
                        diffs.Add($"-{k}({orig.Qty:0.##})");
                    else
                    {
                        if (nw.Qty != orig.Qty) diffs.Add($"{k}:qty {orig.Qty:0.##}->{nw.Qty:0.##}");
                        if (nw.Hrg != orig.Hrg) diffs.Add($"{k}:hrg {orig.Hrg:0}->{nw.Hrg:0}");
                    }
                }
                foreach (var (k, nw) in newMap)
                {
                    if (!origMap.ContainsKey(k)) diffs.Add($"+{k}({nw.Qty:0.##})");
                }
            }

            string diffSummary = diffs.Count > 0 ? $"Revisi PO: {string.Join(", ", diffs)}" : string.Empty;
            if (diffSummary.Length > 300) diffSummary = diffSummary[..297] + "...";

            string? poCaraBayar = Convert.ToString(po.CARA_BAYAR)?.Trim();
            string caraBayar = !string.IsNullOrWhiteSpace(req?.CaraBayar)
                ? req!.CaraBayar!.Trim()
                : (!string.IsNullOrEmpty(poCaraBayar) ? poCaraBayar : "Tunai");
            decimal potongan = req?.Potongan ?? (po.POTONGAN is null or DBNull ? 0m : Convert.ToDecimal(po.POTONGAN));
            decimal biayaLain = req?.BiayaLain ?? (po.BIAYA_LAIN is null or DBNull ? 0m : Convert.ToDecimal(po.BIAYA_LAIN));
            string? poNoFaktur = Convert.ToString(po.NOFAKTUR)?.Trim();
            string noFaktur = !string.IsNullOrWhiteSpace(req?.NoFaktur)
                ? req!.NoFaktur!.Trim()
                : (!string.IsNullOrEmpty(poNoFaktur) ? poNoFaktur : no);
            string catatan = !string.IsNullOrWhiteSpace(req?.Catatan)
                ? req!.Catatan!.Trim()
                : (Convert.ToString(po.CATATAN)?.Trim() ?? string.Empty);

            decimal subtotalItems = realizedItems.Sum(i => (i.HargaBeli * i.Qty) - i.Diskon);
            decimal baseTotal = Math.Max(0m, subtotalItems - potongan + biayaLain);
            decimal biayaAdminPersen = req?.BiayaAdminPersen ?? 0m;
            decimal biayaAdmin = (req?.BiayaAdmin ?? 0m) > 0m
                ? req!.BiayaAdmin
                : (biayaAdminPersen > 0m ? Math.Round(baseTotal * biayaAdminPersen / 100m, 0) : 0m);
            decimal totalBeli = Math.Max(0m, baseTotal + biayaAdmin);

            bool isKredit = caraBayar.Equals("Kredit", StringComparison.OrdinalIgnoreCase);
            bool isGiro = caraBayar.Equals("Giro", StringComparison.OrdinalIgnoreCase);
            if (isGiro)
            {
                if (string.IsNullOrWhiteSpace(req?.NoBg))
                    throw new ArgumentException("Nomor Bilyet Giro wajib diisi untuk cara bayar Giro.");
                if ((req?.JmlBg ?? 0m) <= 0m)
                    throw new ArgumentException("Nominal Bilyet Giro harus lebih dari 0.");
            }

            string jenisCicilan = string.IsNullOrWhiteSpace(req?.JenisCicilan) ? "Bulanan" : req!.JenisCicilan!.Trim();
            decimal jmlBayar = isKredit
                ? Math.Max(0m, req?.JmlBayar ?? 0m)
                : isGiro
                    ? Math.Max(0m, req?.JmlBayar ?? 0m)
                    : (req?.JmlBayar is > 0 ? req.JmlBayar.Value : totalBeli);
            decimal jmlBgEfektif = isGiro ? Math.Max(0m, req?.JmlBg ?? 0m) : 0m;
            decimal totalKredit = isKredit
                ? Math.Max(0m, totalBeli - jmlBayar)
                : isGiro
                    ? Math.Max(0m, totalBeli - jmlBayar - jmlBgEfektif)
                    : 0m;
            int statusTerbayar = totalKredit <= 0m ? 1 : 0;
            int jmlCicilan = statusTerbayar == 0 ? Math.Max(1, req?.JmlCicilan ?? 1) : 0;
            DateTime? tglJthTempo = (statusTerbayar == 0)
                ? (req?.TglJatuhTempo?.Date ?? (po.TGL_JTH_TEMPO is null or DBNull ? DateTime.Today.AddDays(30) : Convert.ToDateTime(po.TGL_JTH_TEMPO).Date))
                : null;
            string noBg = isGiro ? (req?.NoBg?.Trim() ?? string.Empty) : string.Empty;
            DateTime? tglBg = isGiro ? (req?.TglBg?.Date ?? DateTime.Today.AddDays(30)) : null;
            string noRefBayar = req?.NoRef?.Trim() ?? string.Empty;
            string nmPemasok = Convert.ToString(po.NAMA_PEMASOK)?.Trim() ?? string.Empty;

            // Jika ada revisi item, ganti isi TRANS_BELI_DETIL sesuai realisasi (sama seperti KASIR.exe)
            if (replaceItems)
            {
                await conn.ExecuteAsync("DELETE FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N", new { N = no }, tx);
            }

            int urutan = 1;
            foreach (var item in realizedItems)
            {
                string kb = item.KodeBarang.Trim();
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, TRIM(SATUAN) AS SATUAN FROM BARANG WHERE TRIM(KODE_BARANG) = @Kd",
                    new { Kd = kb }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{kb}' tidak ditemukan.");

                string nm = Convert.ToString(brg.NAMA_BARANG) ?? kb;
                string sat = Convert.ToString(brg.SATUAN) ?? "PCS";
                decimal sub = (item.HargaBeli * item.Qty) - item.Diskon;

                if (replaceItems)
                {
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
                        Notrans = no,
                        Urutan = urutan++,
                        Kd = kb,
                        Nm = nm,
                        Sat = sat,
                        HrgBeli = item.HargaBeli,
                        HrgJual = item.HargaJual ?? 0m,
                        Qty = item.Qty,
                        Diskon = item.Diskon,
                        Subtotal = sub
                    }, tx);
                }

                await conn.ExecuteAsync("""
                    UPDATE BARANG
                    SET STOK_MASUK = COALESCE(STOK_MASUK, 0) + @Qty,
                        STOK_AKHIR = COALESCE(STOK_AWAL, 0) + (COALESCE(STOK_MASUK, 0) + @Qty) - COALESCE(STOK_KELUAR, 0) + COALESCE(STOK_OPNAME, 0),
                        HRG_BELI = CASE WHEN @UpdBeli = 1 AND @HrgBeli > 0 THEN @HrgBeli ELSE HRG_BELI END,
                        HRG_JUAL = CASE WHEN @UpdJual = 1 AND @HrgJual > 0 THEN @HrgJual ELSE HRG_JUAL END,
                        "EXP" = CASE WHEN @HasExp = 1 THEN CAST(@ExpDate AS DATE) ELSE "EXP" END,
                        TGL_BELI_AKHIR = CURRENT_DATE,
                        STATUS_TRANS = 1
                    WHERE TRIM(KODE_BARANG) = @Kd
                    """, new
                {
                    Qty = item.Qty,
                    UpdBeli = updBeli,
                    HrgBeli = item.HargaBeli,
                    UpdJual = updJual,
                    HrgJual = item.HargaJual ?? 0m,
                    HasExp = item.ExpDate.HasValue ? 1 : 0,
                    ExpDate = item.ExpDate?.Date,
                    Kd = kb
                }, tx);

                await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, kb, item.Qty, 0);
                await PosService.InsertKartuStokAsync(conn, tx, periode, kb, nm, no, item.Qty, 0);
            }

            await conn.ExecuteAsync("""
                UPDATE TRANS_BELI
                SET STATUS_BELI = 1,
                    TERKIRIM = 1,
                    NOFAKTUR = @NoFaktur,
                    CARA_BAYAR = @CaraBayar,
                    POTONGAN = @Potongan,
                    BIAYA_LAIN = @BiayaLain,
                    BIAYA_ADMIN_PERSEN = @BiayaAdminPersen,
                    BIAYA_ADMIN = @BiayaAdmin,
                    NOREF = CASE WHEN @NoRef <> '' THEN @NoRef ELSE NOREF END,
                    NOBG = @NoBg,
                    JMLBG = @JmlBg,
                    TGLBG = @TglBg,
                    JML_BAYAR = @JmlBayar,
                    TOTAL_KREDIT = @TotalKredit,
                    STATUS_TERBAYAR = @StatusTerbayar,
                    JNS_CICILAN = @JnsCicilan,
                    JML_CICILAN = @JmlCicilan,
                    TGL_JTH_TEMPO = @TglJthTempo,
                    CATATAN = @Catatan,
                    CATATAN_PENERIMAAN = CASE WHEN @Diff <> '' THEN @Diff ELSE CATATAN_PENERIMAAN END,
                    KODE_PENERIMA = @KdKar,
                    NAMA_PENERIMA = @NmKar,
                    TGL_TERIMA_PO = CURRENT_DATE
                WHERE TRIM(NOTRANS) = @N
                """, new
            {
                NoFaktur = noFaktur,
                CaraBayar = caraBayar,
                Potongan = potongan,
                BiayaLain = biayaLain,
                BiayaAdminPersen = biayaAdminPersen,
                BiayaAdmin = biayaAdmin,
                NoRef = noRefBayar,
                NoBg = noBg,
                JmlBg = jmlBgEfektif,
                TglBg = tglBg,
                JmlBayar = jmlBayar,
                TotalKredit = totalKredit,
                StatusTerbayar = statusTerbayar,
                JnsCicilan = statusTerbayar == 0 ? jenisCicilan : "",
                JmlCicilan = jmlCicilan,
                TglJthTempo = tglJthTempo,
                Catatan = catatan,
                Diff = diffSummary,
                KdKar = kodeKaryawan,
                NmKar = namaKaryawan,
                N = no
            }, tx);

            if (isGiro && !string.IsNullOrWhiteSpace(noBg) && jmlBgEfektif > 0m)
            {
                var bgKet = $"Terima PO {no} - {nmPemasok}" + (string.IsNullOrWhiteSpace(req?.KodeBank) ? "" : $" ({req!.KodeBank!.Trim()})");
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_BG (NO_BG, JML_BG, TGL_PROSES, JATUH_TEMPO, NOREF, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN)
                    VALUES (@Bg, @Jml, CURRENT_DATE, @Jt, @Ref, @Ket, @KdKar, @NmKar)
                    """, new { Bg = noBg, Jml = jmlBgEfektif, Jt = tglBg!.Value, Ref = no, Ket = bgKet, KdKar = kodeKaryawan, NmKar = namaKaryawan }, tx);
            }

            if (statusTerbayar == 0 && totalKredit > 0m)
            {
                await conn.ExecuteAsync("DELETE FROM TRANS_BELI_CICILAN WHERE TRIM(NOTRANS) = @No", new { No = no }, tx);
                await InsertPurchaseInstallmentsAsync(conn, tx, no, totalKredit, jmlCicilan, jenisCicilan, tglJthTempo, kodeKaryawan, namaKaryawan);
            }

            if (diffs.Count > 0)
            {
                await UserLogService.WriteAsync(conn, tx, kodeKaryawan, no, diffSummary, "TERIMA_PO");
            }

            return new
            {
                Notrans = no,
                Received = true,
                Gudang = gudang,
                ItemCount = realizedItems.Count,
                TotalBeli = totalBeli,
                CaraBayar = caraBayar,
                StatusTerbayar = statusTerbayar,
                HasChanges = diffs.Count > 0,
                DiffSummary = diffSummary
            };
        });
    }

    public async Task<object> PayPayableAsync(string notrans, InstallmentPayRequest req, string kodeKaryawan, string namaKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            await PayPayableInTransactionAsync(conn, tx, notrans, req, kodeKaryawan, namaKaryawan, req.AutoPostToCashBook, req.CashBookGroup));
    }

    public async Task<object> BatchPayPayablesAsync(
        IReadOnlyList<(string Notrans, int SetoranKe, decimal JmlBayar, decimal Potongan, decimal Denda, string? Keterangan)> items,
        string caraBayar,
        DateTime tglBayar,
        string? kodeBank,
        string? noRef,
        string? noBg,
        DateTime? tglBg,
        string? keterangan,
        bool autoPostToCashBook,
        string? cashBookGroup,
        string kodeKaryawan,
        string namaKaryawan)
    {
        if (items is null || items.Count == 0)
            throw new ArgumentException("Daftar pembayaran hutang tidak boleh kosong.");

        var cara = string.IsNullOrWhiteSpace(caraBayar) ? "Tunai" : caraBayar.Trim();
        var tgl = tglBayar.Date;
        var extraParts = new List<string> { $"Bayar {cara}" };
        if (!string.IsNullOrWhiteSpace(kodeBank)) extraParts.Add($"Bank: {kodeBank.Trim()}");
        if (!string.IsNullOrWhiteSpace(noRef)) extraParts.Add($"Ref: {noRef.Trim()}");
        if (!string.IsNullOrWhiteSpace(noBg)) extraParts.Add($"BG: {noBg.Trim()}");
        var metaTag = string.Join(" · ", extraParts);

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            int paid = 0;
            decimal totalBayar = 0m, totalPotongan = 0m, totalDenda = 0m;
            var results = new List<object>();
            var notransSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? firstSupplierCode = null;

            foreach (var it in items)
            {
                if (it.JmlBayar <= 0m && it.Potongan <= 0m) continue;
                var rawNote = !string.IsNullOrWhiteSpace(it.Keterangan) ? it.Keterangan.Trim() : keterangan?.Trim();
                var fullNote = string.IsNullOrWhiteSpace(rawNote) ? metaTag : $"{metaTag} · {rawNote}";
                if (fullNote.Length > 200) fullNote = fullNote[..197] + "...";

                var r = await PayPayableInTransactionAsync(conn, tx, it.Notrans, new InstallmentPayRequest
                {
                    SetoranKe = it.SetoranKe,
                    JmlBayar = it.JmlBayar,
                    Potongan = it.Potongan,
                    Denda = it.Denda,
                    CaraBayar = cara,
                    TglBayar = tgl,
                    KodeBank = kodeBank,
                    NoRef = noRef,
                    Keterangan = fullNote,
                    AutoPostToCashBook = false
                }, kodeKaryawan, namaKaryawan, false, null);

                if (firstSupplierCode is null)
                {
                    firstSupplierCode = await conn.ExecuteScalarAsync<string?>(
                        "SELECT FIRST 1 TRIM(COALESCE(KODE_PEMASOK, '')) FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)",
                        new { N = it.Notrans.Trim() }, tx);
                }

                results.Add(r);
                notransSet.Add(it.Notrans.Trim());
                totalBayar += it.JmlBayar;
                totalPotongan += it.Potongan;
                totalDenda += it.Denda;
                paid++;
            }

            if (paid == 0)
                throw new ArgumentException("Tidak ada nominal pembayaran atau potongan yang valid.");

            bool isGiro = cara.Equals("Giro", StringComparison.OrdinalIgnoreCase);
            if (isGiro && !string.IsNullOrWhiteSpace(noBg) && totalBayar > 0m)
            {
                var bgClean = noBg.Trim();
                var refStr = string.Join(",", notransSet);
                if (refStr.Length > 50) refStr = refStr[..50];
                var bgKet = $"Pelunasan Hutang {refStr}" + (string.IsNullOrWhiteSpace(kodeBank) ? "" : $" ({kodeBank.Trim()})");
                if (bgKet.Length > 200) bgKet = bgKet[..197] + "...";
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_BG (NO_BG, JML_BG, TGL_PROSES, JATUH_TEMPO, NOREF, KETERANGAN, KODE_KARYAWAN, NAMA_KARYAWAN)
                    VALUES (@Bg, @Jml, @Tgl, @Jt, @Ref, @Ket, @KdKar, @NmKar)
                    """, new
                {
                    Bg = bgClean,
                    Jml = totalBayar,
                    Tgl = tgl,
                    Jt = (tglBg ?? tgl.AddDays(30)).Date,
                    Ref = refStr,
                    Ket = bgKet,
                    KdKar = kodeKaryawan,
                    NmKar = namaKaryawan
                }, tx);
            }

            string? cashNotrans = null;
            if (autoPostToCashBook && !isGiro && totalBayar > 0m)
            {
                int? aktifKasRaw = await conn.ExecuteScalarAsync<int?>("SELECT FIRST 1 COALESCE(AKTIFKAS, 1) FROM SETING", transaction: tx);
                if (!aktifKasRaw.HasValue || aktifKasRaw.Value != 0)
                {
                    string cashGroup = PettyCashLedgerHelper.ResolveDefaultCashGroup(cashBookGroup, cara);
                    string refJoined = string.Join(", ", notransSet.Take(4)) + (notransSet.Count > 4 ? $" (+{notransSet.Count - 4})" : "");
                    var (_, pcNo) = await PettyCashLedgerHelper.InsertEntryAsync(
                        conn, tx,
                        cashGroup, "Keluar", totalBayar,
                        $"Pembayaran Hutang ({cara}) · Faktur: {refJoined}",
                        kodeKaryawan, namaKaryawan,
                        tgl: tgl,
                        noInvoice: notransSet.FirstOrDefault(),
                        jenisBiaya: "Pembayaran Hutang",
                        kodePemasok: firstSupplierCode);
                    cashNotrans = pcNo;
                }
            }

            return new
            {
                Paid = paid,
                TotalBayar = totalBayar,
                TotalPotongan = totalPotongan,
                TotalDenda = totalDenda,
                TglBayar = tgl,
                CaraBayar = cara,
                KodeBank = kodeBank,
                NoRef = noRef,
                NoBg = noBg,
                CashBookNotrans = cashNotrans,
                Items = results
            };
        });
    }

    private static async Task<object> PayPayableInTransactionAsync(
        System.Data.IDbConnection conn,
        System.Data.IDbTransaction tx,
        string notrans,
        InstallmentPayRequest req,
        string kodeKaryawan,
        string namaKaryawan,
        bool autoPostCashBook,
        string? cashBookGroup)
    {
        if (req.JmlBayar < 0m) throw new ArgumentException("Nominal pembayaran tidak boleh negatif.");
        if (req.Potongan < 0m) throw new ArgumentException("Potongan tidak boleh negatif.");
        if (req.Denda < 0m) throw new ArgumentException("Denda tidak boleh negatif.");
        if (req.JmlBayar == 0m && req.Potongan == 0m) throw new ArgumentException("Nominal bayar atau potongan harus > 0.");

        var no = notrans.Trim();
        var tglBayar = (req.TglBayar ?? DateTime.Today).Date;
        var cara = string.IsNullOrWhiteSpace(req.CaraBayar) ? "Tunai" : req.CaraBayar.Trim();

        var cur = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                COALESCE(JMLBAYAR, 0) AS TAGIHAN,
                COALESCE(JMLTERBAYAR, 0) AS TERBAYAR_LAMA,
                COALESCE(POTONGAN, 0) AS POT_LAMA,
                COALESCE(DENDA, 0) AS DENDA_LAMA,
                COALESCE(TERBAYAR, 0) AS TERBAYAR
            FROM TRANS_BELI_CICILAN
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND SETORANKE = @Ke
            """, new { No = no, Ke = req.SetoranKe }, tx)
            ?? throw new KeyNotFoundException($"Cicilan #{req.SetoranKe} untuk faktur '{no}' tidak ditemukan.");

        if (Convert.ToInt32(cur.TERBAYAR ?? 0) == 1)
            throw new InvalidOperationException($"Cicilan #{req.SetoranKe} untuk faktur '{no}' sudah lunas.");

        decimal tagihan = Convert.ToDecimal(cur.TAGIHAN ?? 0m);
        decimal terbayarLama = Convert.ToDecimal(cur.TERBAYAR_LAMA ?? 0m);
        decimal potLama = Convert.ToDecimal(cur.POT_LAMA ?? 0m);
        decimal dendaLama = Convert.ToDecimal(cur.DENDA_LAMA ?? 0m);

        decimal newTerbayar = terbayarLama + req.JmlBayar;
        decimal newPot = potLama + req.Potongan;
        decimal newDenda = dendaLama + req.Denda;
        decimal totalKewajiban = tagihan + newDenda;
        decimal maxTambahan = Math.Max(0m, totalKewajiban - (terbayarLama + potLama));
        if ((req.JmlBayar + req.Potongan) > maxTambahan + 0.01m)
            throw new ArgumentException($"Pembayaran + potongan (Rp {(req.JmlBayar + req.Potongan):N0}) melebihi sisa kewajiban termin #{req.SetoranKe} (Rp {maxTambahan:N0}).");

        int isSettled = (newTerbayar + newPot) >= totalKewajiban ? 1 : 0;

        await conn.ExecuteAsync("""
            UPDATE TRANS_BELI_CICILAN
            SET JMLTERBAYAR = @NewTerbayar,
                POTONGAN = @NewPot,
                DENDA = @NewDenda,
                TERBAYAR = @IsSettled,
                TGLBAYAR = @TglBayar,
                KETERANGAN = @Ket,
                KODE_KARYAWAN = @KdKar,
                NAMA_KARYAWAN = @NmKar
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND SETORANKE = @Ke
            """, new
        {
            NewTerbayar = newTerbayar,
            NewPot = newPot,
            NewDenda = newDenda,
            IsSettled = isSettled,
            TglBayar = tglBayar,
            Ket = req.Keterangan ?? "",
            KdKar = kodeKaryawan,
            NmKar = namaKaryawan,
            No = no,
            Ke = req.SetoranKe
        }, tx);

        var unpaid = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM TRANS_BELI_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND COALESCE(TERBAYAR, 0) = 0",
            new { No = no }, tx);

        await conn.ExecuteAsync("""
            UPDATE TRANS_BELI
            SET JML_BAYAR = COALESCE(JML_BAYAR, 0) + @Bayar,
                STATUS_TERBAYAR = CASE WHEN @Unpaid = 0 THEN 1 ELSE 0 END
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)
            """, new { Bayar = req.JmlBayar, Unpaid = unpaid, No = no }, tx);

        string? cashNotrans = null;
        if (autoPostCashBook && !cara.Equals("Giro", StringComparison.OrdinalIgnoreCase) && req.JmlBayar > 0m)
        {
            int? aktifKasRaw = await conn.ExecuteScalarAsync<int?>("SELECT FIRST 1 COALESCE(AKTIFKAS, 1) FROM SETING", transaction: tx);
            if (!aktifKasRaw.HasValue || aktifKasRaw.Value != 0)
            {
                var supCode = await conn.ExecuteScalarAsync<string?>(
                    "SELECT FIRST 1 TRIM(COALESCE(KODE_PEMASOK, '')) FROM TRANS_BELI WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)",
                    new { No = no }, tx);
                string cashGroup = PettyCashLedgerHelper.ResolveDefaultCashGroup(cashBookGroup, cara);
                var (_, pcNo) = await PettyCashLedgerHelper.InsertEntryAsync(
                    conn, tx,
                    cashGroup, "Keluar", req.JmlBayar,
                    $"Pembayaran Hutang #{req.SetoranKe} {no} ({cara})",
                    kodeKaryawan, namaKaryawan,
                    tgl: tglBayar,
                    noInvoice: no,
                    jenisBiaya: "Pembayaran Hutang",
                    kodePemasok: supCode);
                cashNotrans = pcNo;
            }
        }

        await UserLogService.WriteAsync(conn, tx, kodeKaryawan, no,
            $"Bayar Hutang #{req.SetoranKe} {no} Rp {req.JmlBayar:N0} ({cara})", "UPDATE");

        return new
        {
            Notrans = no,
            req.SetoranKe,
            req.JmlBayar,
            req.Potongan,
            req.Denda,
            CicilanLunas = isSettled == 1,
            FakturLunas = unpaid == 0,
            Lunas = unpaid == 0,
            SisaCicilan = Math.Max(0m, totalKewajiban - (newTerbayar + newPot)),
            CashBookNotrans = cashNotrans
        };
    }

    public async Task<object> CreatePurchaseReturnAsync(PurchaseReturnRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (string.IsNullOrWhiteSpace(req.NoRefPembelian))
            throw new ArgumentException("Nomor faktur pembelian asal wajib diisi.");
        if (req.Items is null || req.Items.Count == 0)
            throw new ArgumentException("Daftar barang retur pembelian tidak boleh kosong.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var refNo = req.NoRefPembelian.Trim();
            var orig = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_BELI WHERE TRIM(NOTRANS) = @N", new { N = refNo }, tx)
                ?? throw new KeyNotFoundException($"Pembelian '{refNo}' tidak ditemukan.");
            var seting = await conn.QueryFirstAsync<dynamic>("SELECT FIRST 1 TRIM(PREFIK_RETUR_BELI) AS PREFIK, TRIM(GUDANG_PEMBELIAN) AS GUDANG FROM SETING", transaction: tx);
            string prefik = PickNonEmpty("PR", Convert.ToString(seting.PREFIK));
            string gudang = PickNonEmpty("GD01", req.KodeGudang, Convert.ToString(seting.GUDANG));
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_BELI_ID, 1) FROM RDB$DATABASE", transaction: tx);
            DateTime tglRetur = (req.TglRetur ?? DateTime.Today).Date;
            string notrans = $"{prefik}{tglRetur:yyMMdd}{nextTid:D6}";

            decimal total = 0m;
            var items = new List<(string Kd, string Nm, string Sat, decimal Hb, decimal Qty)>();
            foreach (var it in req.Items)
            {
                if (it.Qty <= 0)
                    throw new ArgumentException($"Qty retur untuk '{it.KodeBarang}' harus lebih dari 0.");

                var d = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM TRANS_BELI_DETIL WHERE TRIM(NOTRANS) = @N AND TRIM(KODE_BARANG) = @K",
                    new { N = refNo, K = it.KodeBarang.Trim() }, tx)
                    ?? throw new KeyNotFoundException($"Barang '{it.KodeBarang}' tidak ditemukan di faktur '{refNo}'.");

                decimal qtyAsal = Convert.ToDecimal(d.QTY ?? 0m);
                decimal alreadyRet = Convert.ToDecimal(d.JML_RETUR ?? 0m);
                decimal maxRet = Math.Max(0m, qtyAsal - alreadyRet);
                if (it.Qty > maxRet)
                    throw new InvalidOperationException($"Qty retur '{it.KodeBarang}' ({it.Qty:0.##}) melebihi sisa yang dapat diretur ({maxRet:0.##}).");

                decimal hb = Convert.ToDecimal(d.HRG_BELI);
                total += hb * it.Qty;
                items.Add((it.KodeBarang.Trim(), Convert.ToString(d.NAMA_BARANG) ?? it.KodeBarang, Convert.ToString(d.SATUAN) ?? "PCS", hb, it.Qty));
            }

            bool origDebtUnpaid = Convert.ToInt32(orig.STATUS_TERBAYAR ?? 1) == 0;
            string settlement = !string.IsNullOrWhiteSpace(req.MetodePenyelesaian)
                ? req.MetodePenyelesaian.Trim()
                : (origDebtUnpaid ? "Potong Hutang" : "Refund Tunai");

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_BELI (NOTRANS, KODE, TGL_TRANS, KETERANGAN, KODE_PEMASOK, NAMA_PEMASOK, CARA_BAYAR, KODE_KARYAWAN, NAMA_KARYAWAN, STATUS_BELI, TERKIRIM, JML_BAYAR, STATUS_TERBAYAR, NOREF, KODE_PERIODE)
                VALUES (@No, @Kd, @Tgl, @Ket, @Kp, @Np, @Cb, @KdKar, @NmKar, 1, 1, @Tot, 1, @Ref, @Per)
                """, new
            {
                No = notrans, Kd = prefik, Tgl = tglRetur, Ket = req.Keterangan ?? "",
                Kp = Convert.ToString(orig.KODE_PEMASOK), Np = Convert.ToString(orig.NAMA_PEMASOK),
                Cb = settlement.Length > 20 ? settlement[..20] : settlement,
                KdKar = kodeKaryawan, NmKar = namaKaryawan, Tot = total, Ref = refNo, Per = periode
            }, tx);

            int ur = 1;
            int stockUpdatedCount = 0;
            foreach (var it in items)
            {
                await conn.ExecuteAsync("UPDATE BARANG SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Q WHERE TRIM(KODE_BARANG) = @K", new { Q = it.Qty, K = it.Kd }, tx);
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_BELI_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, SATUAN, HRG_BELI, QTY, JML_RETUR, SUBTOTAL, KONVERSI)
                    VALUES (@No, @Ur, @Kd, @Nm, @Sat, @Hb, @Qty, @Qty, @Sub, 1)
                    """, new { No = notrans, Ur = ur++, Kd = it.Kd, Nm = it.Nm, Sat = it.Sat, Hb = it.Hb, Qty = it.Qty, Sub = it.Hb * it.Qty }, tx);
                await conn.ExecuteAsync("UPDATE TRANS_BELI_DETIL SET JML_RETUR = COALESCE(JML_RETUR, 0) + @Q WHERE TRIM(NOTRANS) = @Ref AND TRIM(KODE_BARANG) = @K",
                    new { Q = it.Qty, Ref = refNo, K = it.Kd }, tx);
                await PosService.UpdateGudangStockAsync(conn, tx, periode, gudang, it.Kd, 0, it.Qty);
                await PosService.InsertKartuStokAsync(conn, tx, periode, it.Kd, it.Nm, notrans, 0, it.Qty);
                stockUpdatedCount++;
            }

            await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans,
                $"Retur Beli {notrans} (Ref {refNo}) Rp {total:N0} [{settlement}] {(req.Keterangan ?? "").Trim()}", "INSERT");

            return new
            {
                Notrans = notrans,
                TotalRetur = total,
                ReturnNo = notrans,
                RefNo = refNo,
                TotalReturn = total,
                SettlementMethod = settlement,
                StockUpdatedCount = stockUpdatedCount,
                BalanceAdjusted = 0m,
                Keterangan = req.Keterangan ?? string.Empty,
                Items = items.Select(i => new { KodeBarang = i.Kd, NamaBarang = i.Nm, Satuan = i.Sat, Qty = i.Qty, Harga = i.Hb, Subtotal = i.Hb * i.Qty }).ToList()
            };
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
            string kode = await MasterCodeGenerator.ComputeNextBranchMutationCodeAsync(conn, tx);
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
            string prefik = PickNonEmpty("PS", Convert.ToString(seting.PREFIK));
            string gudang = PickNonEmpty("GD01", req.KodeGudang, Convert.ToString(seting.GUDANG));
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx)
                ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_PENYESUAIAN_STOK_ID, 1) FROM RDB$DATABASE", transaction: tx);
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
                        TGLOPNAME_LALU = TGLOPNAME_AKHIR,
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


using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Config;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;

namespace KasirApiService.Core.Services;

public sealed class PosService
{
    private readonly IFirebirdDbFactory _db;
    private readonly PricingPromoService _pricing;
    private readonly IExtendedSettingsProvider? _extSettings;

    public PosService(IFirebirdDbFactory db, PricingPromoService pricing, IExtendedSettingsProvider? extSettings = null)
    {
        _db = db;
        _pricing = pricing;
        _extSettings = extSettings;
    }

    private static string PickNonEmpty(string fallback, params string?[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c)) return c.Trim();
        return fallback;
    }

    public Task<object> CreateSaleAsync(
        CreateSaleRequest req,
        string kodeKaryawan,
        string namaKaryawan,
        bool callerIsPrivileged = false,
        string? authorizedSupervisorId = null,
        string? authorizedSupervisorName = null) =>
        CreateSaleCoreAsync(req, kodeKaryawan, namaKaryawan, callerIsPrivileged, authorizedSupervisorId, authorizedSupervisorName);

    private static async Task EnsureTransExtTableExistsAsync(FbConnection conn)
    {
        var exists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RDB$RELATIONS WHERE RDB$RELATION_NAME = 'API_TRANS_JUAL_EXT'");
        if (exists == 0)
        {
            await conn.ExecuteAsync("""
                CREATE TABLE API_TRANS_JUAL_EXT (
                    NOTRANS VARCHAR(30) NOT NULL PRIMARY KEY,
                    PPN_PERSEN NUMERIC(15,2) DEFAULT 0,
                    PPN_NOMINAL NUMERIC(15,2) DEFAULT 0,
                    PEMBULATAN_NOMINAL NUMERIC(15,2) DEFAULT 0,
                    BIAYA_LAIN_MURNI NUMERIC(15,2) DEFAULT 0
                )
                """);
        }
    }

    private async Task<object> CreateSaleCoreAsync(
        CreateSaleRequest req,
        string kodeKaryawan,
        string namaKaryawan,
        bool callerIsPrivileged,
        string? authorizedSupervisorId,
        string? authorizedSupervisorName)
    {
        if (req.Items.Count == 0)
            throw new ArgumentException("Daftar item transaksi tidak boleh kosong.");

        // Resolve quotes before opening write transaction
        var quotes = new List<(SaleItemRequest Req, ItemPriceQuote Quote, decimal OrigHarga, decimal OrigDiscPct, decimal OrigDiscNom)>();
        foreach (var item in req.Items)
        {
            var q = await _pricing.QuoteItemAsync(item.KodeBarang, item.Qty, req.KodePelanggan, item.SatuanJual)
                ?? throw new KeyNotFoundException($"Barang '{item.KodeBarang}' tidak ditemukan.");
            decimal origHarga = q.HargaSatuan;
            decimal origDiscPct = q.DiskonPersen;
            decimal origDiscNom = q.DiskonNominal;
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
            quotes.Add((item, q, origHarga, origDiscPct, origDiscNom));
        }

        decimal configuredPpnPersen = Math.Max(0m, _extSettings?.GetDecimal("ppnPersen", 0m) ?? 0m);
        if (configuredPpnPersen > 0m)
        {
            await using var prepConn = _db.CreateConnection();
            await prepConn.OpenAsync();
            await EnsureTransExtTableExistsAsync(prepConn);
        }

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var seting = await conn.QueryFirstAsync<dynamic>("""
                SELECT FIRST 1
                    TRIM(PREFIK_JUAL) AS PREFIK_JUAL,
                    TRIM(GUDANG_PENJUALAN) AS GUDANG_PENJUALAN,
                    COALESCE(NILAI_POIN, 0) AS NILAI_POIN,
                    COALESCE(IJIN_STOKMIN, 1) AS IJIN_STOKMIN,
                    COALESCE(IJIN_USER_UPDATE_JUAL, 0) AS IJIN_USER_UPDATE_JUAL,
                    COALESCE(IJIN_USER_UPDATE_DISKON, 0) AS IJIN_USER_UPDATE_DISKON,
                    COALESCE(PEMBULATAN, 0) AS PEMBULATAN,
                    COALESCE(MIN_BELI_VOUCHER, 0) AS MIN_BELI_VOUCHER,
                    COALESCE(POIN_DARI_TOTALJUAL, 0) AS POIN_DARI_TOTALJUAL,
                    TRIM(COALESCE(OPERATOR, '>=')) AS POIN_OP,
                    COALESCE(NOMINAL, 0) AS POIN_NOMINAL,
                    COALESCE(POIN_BONUS, 0) AS POIN_BONUS,
                    COALESCE(PROMOVCR_AKTIF, 0) AS PROMOVCR_AKTIF,
                    COALESCE(PROMOVCR_MINTRANS, 0) AS PROMOVCR_MINTRANS,
                    COALESCE(PROMOVCR_NOMINAL, 0) AS PROMOVCR_NOMINAL,
                    COALESCE(PROMOVCR_MASA, 30) AS PROMOVCR_MASA
                FROM SETING
                """, transaction: tx);
            string prefik = PickNonEmpty("TS", Convert.ToString(seting.PREFIK_JUAL));
            decimal nilaiSatuPoin = Convert.ToDecimal(seting.NILAI_POIN ?? 0m);
            int ijinStokMin = Convert.ToInt32(seting.IJIN_STOKMIN ?? 1);
            int ijinUpdateJual = Convert.ToInt32(seting.IJIN_USER_UPDATE_JUAL ?? 0);
            int ijinUpdateDiskon = Convert.ToInt32(seting.IJIN_USER_UPDATE_DISKON ?? 0);
            decimal pembulatan = Convert.ToDecimal(seting.PEMBULATAN ?? 0m);
            decimal minBeliVoucher = Convert.ToDecimal(seting.MIN_BELI_VOUCHER ?? 0m);
            string gudang = PickNonEmpty("GD01", req.KodeGudang, Convert.ToString(seting.GUDANG_PENJUALAN));
            bool blockBelowCost = (_extSettings?.GetBool("blockBelowCost") ?? false) || req.BlockBelowCost;
            bool hasSupervisorPrivilege = callerIsPrivileged || !string.IsNullOrWhiteSpace(authorizedSupervisorId);
            string supervisorActor = !string.IsNullOrWhiteSpace(authorizedSupervisorId)
                ? $"{authorizedSupervisorId} ({authorizedSupervisorName ?? authorizedSupervisorId})"
                : $"{kodeKaryawan} ({namaKaryawan})";

            var kdPelClean = string.IsNullOrWhiteSpace(req.KodePelanggan) ? "Tunai" : req.KodePelanggan.Trim();

            // Validasi stok, izin edit harga/diskon item, & stok komponen BARANG_GABUNGAN
            var bundleMap = new Dictionary<string, List<(string KodeKomponen, string NamaKomponen, decimal Jml)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (item, q, origHarga, origDiscPct, origDiscNom) in quotes)
            {
                if (!hasSupervisorPrivilege && ijinUpdateJual == 0
                    && item.HargaJualOverride.HasValue && item.HargaJualOverride.Value > 0m
                    && Math.Abs(item.HargaJualOverride.Value - origHarga) > 0.01m)
                {
                    throw new InvalidOperationException($"Kasir tidak diizinkan mengubah harga jual '{q.NamaBarang}'. Diperlukan otorisasi Supervisor.");
                }

                bool itemManualDisc = (item.DiskonNominal > 0m && Math.Abs(item.DiskonNominal - origDiscNom) > 0.01m)
                    || (item.DiskonPersen > 0m && Math.Abs(item.DiskonPersen - origDiscPct) > 0.01m);
                if (!hasSupervisorPrivilege && ijinUpdateDiskon == 0 && itemManualDisc)
                {
                    throw new InvalidOperationException($"Kasir tidak diizinkan memberi diskon manual pada '{q.NamaBarang}'. Diperlukan otorisasi Supervisor.");
                }

                decimal qtyDasar = item.Qty * Math.Max(1m, q.JmlKonversi);
                if (ijinStokMin == 0 && q.StokAkhir < qtyDasar)
                    throw new InvalidOperationException($"Maaf Stok Barang '{q.NamaBarang}' tidak mencukupi. Stok tersedia: {q.StokAkhir:0.##}.");

                var comps = (await conn.QueryAsync<dynamic>("""
                    SELECT TRIM(g.KODE_BARANG) AS KODE_KOMPONEN, TRIM(COALESCE(b.NAMA_BARANG, g.KODE_BARANG)) AS NAMA_KOMPONEN,
                           COALESCE(g.JML, 1) AS JML, COALESCE(b.STOK_AKHIR, 0) AS STOK_AKHIR
                    FROM BARANG_GABUNGAN g
                    LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(g.KODE_BARANG)
                    WHERE TRIM(g.KODE_GABUNGAN) = @Kg
                    """, new { Kg = q.KodeBarang }, tx)).ToList();
                if (comps.Count > 0)
                {
                    var list = new List<(string, string, decimal)>();
                    foreach (var c in comps)
                    {
                        string ck = Convert.ToString(c.KODE_KOMPONEN)?.Trim() ?? string.Empty;
                        string cn = Convert.ToString(c.NAMA_KOMPONEN)?.Trim() ?? ck;
                        decimal cj = Convert.ToDecimal(c.JML ?? 1m);
                        decimal cs = Convert.ToDecimal(c.STOK_AKHIR ?? 0m);
                        if (ijinStokMin == 0 && cs < (qtyDasar * cj))
                            throw new InvalidOperationException($"Stok komponen paket '{cn}' tidak mencukupi (tersedia {cs:0.##}, butuh {qtyDasar * cj:0.##}).");
                        list.Add((ck, cn, cj));
                    }
                    bundleMap[q.KodeBarang] = list;
                }
            }

            decimal subtotalItems = quotes.Sum(x => x.Quote.Subtotal);
            decimal effectiveDiskonPersen = req.DiskonPersen;
            CartTotalPromoResult? cartPromo = subtotalItems > 0m ? await _pricing.EvaluateCartTotalPromoAsync(subtotalItems) : null;
            if (effectiveDiskonPersen <= 0m && req.NilaiVoucher <= 0m && cartPromo is not null && cartPromo.PotonganPersen > 0m)
                effectiveDiskonPersen = cartPromo.PotonganPersen;

            if (!hasSupervisorPrivilege && ijinUpdateDiskon == 0)
            {
                decimal autoPct = (req.NilaiVoucher <= 0m && cartPromo is not null) ? cartPromo.PotonganPersen : 0m;
                bool invoiceManualDisc = req.Potongan > 0m
                    || (req.DiskonPersen > 0m && Math.Abs(req.DiskonPersen - autoPct) > 0.01m);
                if (invoiceManualDisc)
                    throw new InvalidOperationException("Kasir tidak diizinkan memberi diskon atau potongan faktur manual tanpa otorisasi Supervisor.");
            }

            if (req.NilaiVoucher > 0m && (effectiveDiskonPersen > 0m || req.Potongan > 0m))
                throw new InvalidOperationException("Pembayaran memakai voucher tidak dapat digabung dengan diskon faktur.");

            decimal diskonFaktur = effectiveDiskonPersen > 0m ? Math.Round(subtotalItems * (effectiveDiskonPersen / 100m), 2, MidpointRounding.AwayFromZero) : 0m;

            // Validasi jual di bawah HPP secara neto (termasuk diskon baris, diskon faktur, potongan, & voucher)
            var belowCostViolations = new List<string>();
            if (blockBelowCost)
            {
                decimal invoiceKeepRatio = subtotalItems > 0m
                    ? Math.Max(0m, subtotalItems - diskonFaktur - req.Potongan - req.NilaiVoucher) / subtotalItems
                    : 1m;
                foreach (var (item, q, _, _, _) in quotes)
                {
                    if (q.HargaBeli <= 0m) continue;
                    decimal qtyDasar = item.Qty * Math.Max(1m, q.JmlKonversi);
                    if (qtyDasar <= 0m) continue;
                    decimal lineNetAfterInvoice = Math.Max(0m, q.Subtotal * invoiceKeepRatio);
                    decimal effectiveUnitBase = lineNetAfterInvoice / qtyDasar;
                    if (effectiveUnitBase + 0.01m < q.HargaBeli)
                        belowCostViolations.Add($"{q.NamaBarang} (Neto Rp {effectiveUnitBase:N0} < Modal Rp {q.HargaBeli:N0})");
                }
                if (belowCostViolations.Count > 0 && !(hasSupervisorPrivilege && req.AllowBelowCostOverride))
                {
                    throw new InvalidOperationException(
                        $"Harga jual neto di bawah harga beli ditolak: {string.Join("; ", belowCostViolations.Take(3))}.");
                }
            }

            decimal dppNet = Math.Max(0m, subtotalItems - diskonFaktur - req.Potongan);
            decimal ppnNominal = configuredPpnPersen > 0m
                ? Math.Round(dppNet * (configuredPpnPersen / 100m), 2, MidpointRounding.AwayFromZero)
                : 0m;
            decimal totalBeforeRound = Math.Max(0m, dppNet + ppnNominal + req.BiayaLain + req.AdminKartuNilai + req.BiayaAdmin);
            decimal totalJual = totalBeforeRound;
            if (pembulatan > 1m)
            {
                var mode = (_extSettings?.GetString("modePembulatan", "KEATAS") ?? "KEATAS").Trim().ToUpperInvariant();
                totalJual = mode switch
                {
                    "KEATAS" => Math.Ceiling(totalBeforeRound / pembulatan) * pembulatan,
                    "KEBAWAH" => Math.Floor(totalBeforeRound / pembulatan) * pembulatan,
                    _ => Math.Round(totalBeforeRound / pembulatan, 0, MidpointRounding.AwayFromZero) * pembulatan
                };
            }
            decimal roundingDiff = totalJual - totalBeforeRound;
            decimal storedBiayaLain = req.BiayaLain + ppnNominal;

            // Gabungkan single KodeVoucher + multi KodeVouchers (FrmBayarPenjualanMultiVcr)
            var voucherCodes = new List<string>();
            if (!string.IsNullOrWhiteSpace(req.KodeVoucher))
                voucherCodes.Add(req.KodeVoucher.Trim());
            if (req.KodeVouchers is not null)
            {
                foreach (var vc in req.KodeVouchers)
                {
                    if (!string.IsNullOrWhiteSpace(vc) && !voucherCodes.Contains(vc.Trim(), StringComparer.OrdinalIgnoreCase))
                        voucherCodes.Add(vc.Trim());
                }
            }

            // Validasi Voucher bila dipakai (termasuk SETING.MIN_BELI_VOUCHER & BARANG.DPT_VOUCHER = 1)
            var voucherMeta = new List<(string Code, int Jml, int Penukaran)>();
            if (voucherCodes.Count > 0 && req.NilaiVoucher > 0)
            {
                decimal eligibleVoucherSubtotal = quotes
                    .Where(x => x.Quote.DptVoucher == 1)
                    .Sum(x => x.Quote.Subtotal);
                if (eligibleVoucherSubtotal <= 0m)
                    throw new InvalidOperationException("Keranjang tidak memiliki barang bertanda Terima Voucher (DPT_VOUCHER = 1).");
                if (minBeliVoucher > 0m && eligibleVoucherSubtotal < minBeliVoucher)
                    throw new InvalidOperationException($"Subtotal item yang menerima voucher (Rp {eligibleVoucherSubtotal:N0}) kurang dari minimum pembelian voucher (Rp {minBeliVoucher:N0}).");

                foreach (var vCode in voucherCodes)
                {
                    var v = await conn.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT FIRST 1 STATUS, TGL_MULAI, TGL_AKHIR, COALESCE(JML, 0) AS JML, COALESCE(PENUKARAN, 0) AS PENUKARAN FROM VOUCHER WHERE UPPER(TRIM(KODE_VOUCHER)) = UPPER(@Kv)",
                        new { Kv = vCode }, tx)
                        ?? throw new InvalidOperationException($"Voucher '{vCode}' tidak ditemukan.");
                    int vStatus = Convert.ToInt32(v.STATUS ?? 0);
                    if (vStatus != 1)
                        throw new InvalidOperationException($"Voucher '{vCode}' tidak aktif.");
                    DateTime? tMulai = v.TGL_MULAI is null or DBNull ? null : Convert.ToDateTime(v.TGL_MULAI).Date;
                    DateTime? tAkhir = v.TGL_AKHIR is null or DBNull ? null : Convert.ToDateTime(v.TGL_AKHIR).Date;
                    if ((tMulai.HasValue && DateTime.Today < tMulai.Value) || (tAkhir.HasValue && DateTime.Today > tAkhir.Value))
                        throw new InvalidOperationException($"Voucher '{vCode}' di luar masa berlaku.");
                    int jml = Convert.ToInt32(v.JML ?? 0);
                    int pakai = Convert.ToInt32(v.PENUKARAN ?? 0);
                    if (jml > 0 && pakai >= jml)
                        throw new InvalidOperationException($"Kuota voucher '{vCode}' sudah habis.");
                    voucherMeta.Add((vCode, jml, pakai));
                }
            }

            // Validasi Pelanggan, Batas Kredit & Poin Tukar bila dipakai
            dynamic? pelRow = null;
            if (!kdPelClean.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
            {
                pelRow = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 COALESCE(POIN, 0) AS POIN, COALESCE(STPOIN, 0) AS STPOIN, COALESCE(BATAS_KREDIT, 0) AS BATAS_KREDIT, COALESCE(AKTIF, 1) AS AKTIF, EXPIRED FROM PELANGGAN WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                    new { Kp = kdPelClean }, tx);
            }

            // Validasi Pembayaran Kredit hanya untuk Member aktif & belum kedaluwarsa
            if (req.CaraBayar.Equals("Kredit", StringComparison.OrdinalIgnoreCase))
            {
                if (kdPelClean.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Pembayaran kredit hanya berlaku untuk pelanggan member terdaftar.");
                if (pelRow is null)
                    throw new KeyNotFoundException($"Pelanggan '{kdPelClean}' tidak ditemukan.");
                if (Convert.ToInt32(pelRow.AKTIF ?? 1) != 1)
                    throw new InvalidOperationException($"Member '{kdPelClean}' berstatus non-aktif dan tidak dapat melakukan transaksi kredit.");
                DateTime? expKredit = pelRow.EXPIRED is null or DBNull ? null : Convert.ToDateTime(pelRow.EXPIRED).Date;
                if (expKredit.HasValue && expKredit.Value < DateTime.Today)
                    throw new InvalidOperationException($"Keanggotaan member '{kdPelClean}' telah kedaluwarsa pada {expKredit.Value:dd/MM/yyyy} dan tidak dapat melakukan transaksi kredit.");
            }

            decimal nilaiPoinEfektif = req.NilaiPoin;
            if (req.PoinTukar > 0)
            {
                if (kdPelClean.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Penukaran poin hanya berlaku untuk pelanggan member.");
                if (pelRow is null)
                    throw new KeyNotFoundException($"Pelanggan '{kdPelClean}' tidak ditemukan.");
                if (Convert.ToInt32(pelRow.STPOIN ?? 0) != 1)
                    throw new InvalidOperationException("Program poin untuk pelanggan ini tidak aktif.");
                DateTime? exp = pelRow.EXPIRED is null or DBNull ? null : Convert.ToDateTime(pelRow.EXPIRED).Date;
                if (exp.HasValue && exp.Value < DateTime.Today)
                    throw new InvalidOperationException($"Keanggotaan member telah kadaluarsa pada {exp.Value:dd/MM/yyyy}.");
                int saldoPoin = Convert.ToInt32(pelRow.POIN ?? 0);
                if (saldoPoin < req.PoinTukar)
                    throw new InvalidOperationException($"Saldo poin tidak cukup (tersedia {saldoPoin}, dibutuhkan {req.PoinTukar}).");
                if (nilaiPoinEfektif <= 0 && nilaiSatuPoin > 0)
                    nilaiPoinEfektif = req.PoinTukar * nilaiSatuPoin;
            }

            var periode = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1",
                transaction: tx) ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>(
                "SELECT GEN_ID(GEN_TRANS_JUAL_ID, 1) FROM RDB$DATABASE",
                transaction: tx);
            string notrans = $"{prefik}{DateTime.Now:yyMMdd}{nextTid:D6}";

            decimal totalBeli = quotes.Sum(x => x.Quote.HargaBeli * (x.Req.Qty * Math.Max(1m, x.Quote.JmlKonversi)));
            int statusTerbayar = req.CaraBayar.Equals("Kredit", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            decimal totalNonKredit = req.Dibayar + req.NilaiVoucher + req.NilaiKartu + nilaiPoinEfektif;
            decimal totalKredit = statusTerbayar == 0 ? Math.Max(0m, totalJual - totalNonKredit) : 0m;
            if (statusTerbayar == 0 && totalKredit <= 0m) statusTerbayar = 1;

            if (statusTerbayar == 0 && totalKredit > 0m && pelRow is not null)
            {
                decimal batasKredit = Convert.ToDecimal(pelRow.BATAS_KREDIT ?? 0m);
                if (batasKredit > 0m)
                {
                    decimal piutangBerjalan = await conn.ExecuteScalarAsync<decimal>("""
                        SELECT COALESCE(SUM(COALESCE(c.JMLBAYAR, 0) - COALESCE(c.JMLTERBAYAR, 0) - COALESCE(c.POTONGAN, 0)), 0)
                        FROM TRANS_JUAL_CICILAN c
                        JOIN TRANS_JUAL t ON TRIM(t.NOTRANS) = TRIM(c.NOTRANS)
                        WHERE UPPER(TRIM(t.KODE_PELANGGAN)) = UPPER(@Kp) AND COALESCE(c.TERBAYAR, 0) = 0
                        """, new { Kp = kdPelClean }, tx);
                    if (piutangBerjalan + totalKredit > batasKredit)
                    {
                        if (!req.AllowExceedCreditLimit)
                            throw new InvalidOperationException($"Piutang berjalan + kredit baru ({piutangBerjalan + totalKredit:N0}) melebihi batas kredit ({batasKredit:N0}).");
                        await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans,
                            $"Override batas kredit pelanggan {kdPelClean} (Total {piutangBerjalan + totalKredit:N0} > {batasKredit:N0})", "Override");
                    }
                }
            }

            // Auto-generate Promo Voucher bila SETING.PROMOVCR_AKTIF = 1 & memenuhi minimal belanja item DPT_VOUCHER = 1
            int getVoucher = 0;
            string? getVoucherKode = null;
            decimal promoVcrNominal = Convert.ToDecimal(seting.PROMOVCR_NOMINAL ?? 0m);
            decimal promoVcrMin = Convert.ToDecimal(seting.PROMOVCR_MINTRANS ?? 0m);
            if (Convert.ToInt32(seting.PROMOVCR_AKTIF ?? 0) == 1 && promoVcrNominal > 0m)
            {
                decimal eligibleVoucherTotal = 0m;
                foreach (var (_, q, _, _, _) in quotes)
                {
                    int dptVcr = await conn.ExecuteScalarAsync<int>(
                        "SELECT FIRST 1 COALESCE(DPT_VOUCHER, 1) FROM BARANG WHERE TRIM(KODE_BARANG) = @Kb",
                        new { Kb = q.KodeBarang }, tx);
                    if (dptVcr == 1) eligibleVoucherTotal += q.Subtotal;
                }
                if (eligibleVoucherTotal >= promoVcrMin)
                {
                    int masaHari = Math.Max(1, Convert.ToInt32(seting.PROMOVCR_MASA ?? 30));
                    getVoucher = 1;
                    getVoucherKode = await MasterCodeGenerator.ComputeNextVoucherCodeAsync(conn, tx);
                    await conn.ExecuteAsync("""
                        INSERT INTO VOUCHER (KODE_VOUCHER, NILAI, TGL_MULAI, TGL_AKHIR, JML, DITERBITKAN, PENUKARAN, STATUS)
                        VALUES (@Kv, @Nilai, CURRENT_DATE, @Akhir, 1, 1, 0, 1)
                        """, new { Kv = getVoucherKode, Nilai = promoVcrNominal, Akhir = DateTime.Today.AddDays(masaHari) }, tx);
                }
            }

            string? kodeVoucherCombined = voucherCodes.Count > 0 ? string.Join(",", voucherCodes) : null;
            if (kodeVoucherCombined is not null && kodeVoucherCombined.Length > 100)
                kodeVoucherCombined = kodeVoucherCombined[..100];

            await conn.ExecuteAsync("""
                INSERT INTO TRANS_JUAL (
                    NOTRANS, TGL_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR,
                    KODE_KARYAWAN, NAMA_KARYAWAN, DISKON, POTONGAN, BIAYA_LAIN,
                    JNS_CICILAN, JML_CICILAN, TGL_JTH_TEMPO, BIAYA_ADMIN_PERSEN, BIAYA_ADMIN,
                    TOTAL_KREDIT, JML_BAYAR, STATUS_TERBAYAR,
                    KODE_PERIODE, KODE_SETORAN, KODE_VOUCHER, NILAI_VOUCHER, JNS_KARTU, KODE_BANK,
                    NO_REF_BANK, NILAI_KARTU, POIN_TUKAR, NILAI_POIN, TOTAL_TRANS,
                    DIBAYAR, ADMIN_KARTU_NILAI, ADMIN_KARTU_PERSEN, KODE_GUDANG,
                    GET_VOUCHER, GET_VOUCHER_KODE, NOREK, NAMAREK, TOTALHRGBELI
                ) VALUES (
                    @Notrans, CURRENT_DATE, @KdPel, @NmPel, @Kode, @CaraBayar,
                    @KdKar, @NmKar, @Diskon, @Potongan, @BiayaLain,
                    @JnsCicilan, @JmlCicilan, @TglJthTempo, @BiayaAdminPersen, @BiayaAdmin,
                    @TotalKredit, @JmlBayar, @StatusTerbayar,
                    @Periode, @KodeSetoran, @KdVoucher, @NilaiVoucher, @JnsKartu, @KdBank,
                    @NoRefBank, @NilaiKartu, @PoinTukar, @NilaiPoin, @TotalTrans,
                    @Dibayar, @AdminKartuNilai, @AdminKartuPersen, @Gudang,
                    @GetVoucher, @GetVoucherKode, @NoRek, @NamaRek, @TotalHrgBeli
                )
                """, new
            {
                Notrans = notrans,
                KdPel = kdPelClean,
                NmPel = string.IsNullOrWhiteSpace(req.NamaPelanggan) ? "Tunai" : req.NamaPelanggan.Trim(),
                Kode = prefik,
                req.CaraBayar,
                KdKar = kodeKaryawan,
                NmKar = namaKaryawan,
                Diskon = effectiveDiskonPersen,
                req.Potongan,
                BiayaLain = storedBiayaLain,
                JnsCicilan = req.JenisCicilan,
                req.JmlCicilan,
                TglJthTempo = req.TglJatuhTempo?.Date,
                req.BiayaAdminPersen,
                req.BiayaAdmin,
                TotalKredit = totalKredit,
                JmlBayar = statusTerbayar == 0 ? req.Dibayar : totalJual,
                StatusTerbayar = statusTerbayar,
                Periode = periode,
                KodeSetoran = string.IsNullOrWhiteSpace(req.KodeSetoran) ? null : req.KodeSetoran.Trim(),
                KdVoucher = kodeVoucherCombined,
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
                GetVoucher = getVoucher,
                GetVoucherKode = getVoucherKode,
                req.NoRek,
                req.NamaRek,
                TotalHrgBeli = totalBeli
            }, tx);

            int urutan = 1;
            int poinDariItem = 0;
            foreach (var (item, q, _, _, _) in quotes)
            {
                decimal qtyDasar = item.Qty * Math.Max(1m, q.JmlKonversi);
                decimal hrgJualDasar = q.JmlKonversi > 1m ? Math.Round(q.HargaSatuan / q.JmlKonversi, 2) : q.HargaSatuan;
                if (q.StPoinItem == 1 && q.PoinItem > 0)
                    poinDariItem += (int)Math.Floor(q.PoinItem * qtyDasar);

                // Insert detail: Firebird trigger TRANS_JUAL_DETIL_RELASI + TRANS_JUAL_DETIL_UPDATE_STOK
                // will automatically update BARANG.STOK_KELUAR and BARANG.STOK_AKHIR using NEW.QTY (base unit!).
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL_DETIL (
                        NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, HRG_BELI, SATUAN, HRG_JUAL,
                        QTY, SATUAN_JUAL, HRG_JUAL2, QTY_JUAL, DISKON_PERSEN, DISKON,
                        JML_RETUR, SUBTOTAL, JENIS, KODE_GUDANG, TGL_JUAL, TJUAL
                    ) VALUES (
                        @Notrans, @Urutan, @KdBrg, @NmBrg, @HrgBeli, @SatuanDasar, @HrgJualDasar,
                        @QtyDasar, @SatuanJual, @HrgJualSatuan, @QtyJual, @DiskonPersen, @Diskon,
                        0, @Subtotal, 0, @Gudang, CURRENT_DATE, 1
                    )
                    """, new
                {
                    Notrans = notrans,
                    Urutan = urutan++,
                    KdBrg = q.KodeBarang,
                    NmBrg = q.NamaBarang,
                    HrgBeli = q.HargaBeli,
                    SatuanDasar = q.SatuanDasar,
                    HrgJualDasar = hrgJualDasar,
                    QtyDasar = qtyDasar,
                    SatuanJual = q.Satuan,
                    HrgJualSatuan = q.HargaSatuan,
                    QtyJual = item.Qty,
                    q.DiskonPersen,
                    Diskon = q.DiskonNominal,
                    q.Subtotal,
                    Gudang = gudang
                }, tx);

                // Update STOK_BARANG_GUDANG (trigger is INACTIVE) using base-unit qty
                await UpdateGudangStockAsync(conn, tx, periode, gudang, q.KodeBarang, 0, qtyDasar);

                // Write KARTU_STOK (trigger is INACTIVE) using base-unit qty
                await InsertKartuStokAsync(conn, tx, periode, q.KodeBarang, q.NamaBarang, notrans, 0, qtyDasar);

                // Potong stok komponen paket (BARANG_GABUNGAN) bila item ini adalah paket
                if (bundleMap.TryGetValue(q.KodeBarang, out var comps))
                {
                    foreach (var (ck, cn, cj) in comps)
                    {
                        decimal compQty = qtyDasar * cj;
                        await conn.ExecuteAsync(
                            "UPDATE BARANG SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Q, STOK_AKHIR = COALESCE(STOK_AWAL,0)+COALESCE(STOK_MASUK,0)-(COALESCE(STOK_KELUAR,0)+@Q)+COALESCE(STOK_OPNAME,0) WHERE TRIM(KODE_BARANG) = @K",
                            new { Q = compQty, K = ck }, tx);
                        await UpdateGudangStockAsync(conn, tx, periode, gudang, ck, 0, compQty);
                        await InsertKartuStokAsync(conn, tx, periode, ck, cn, notrans, 0, compQty);
                    }
                }
            }

            // Handle Voucher usage (single & multi-voucher)
            foreach (var (vCode, vJml, vPakai) in voucherMeta)
            {
                int newStatus = (vJml <= 1 || (vPakai + 1) >= vJml) ? 0 : 1;
                await conn.ExecuteAsync(
                    "UPDATE VOUCHER SET PENUKARAN = COALESCE(PENUKARAN, 0) + 1, STATUS = @St WHERE UPPER(TRIM(KODE_VOUCHER)) = UPPER(@Kv)",
                    new { St = newStatus, Kv = vCode }, tx);
                await conn.ExecuteAsync("""
                    INSERT INTO VOUCHER_PAKAI (KODE_VOUCHER, KODE_PELANGGAN, TGL_PENUKARAN, JAM_PENUKARAN, NOTRANS)
                    VALUES (@Kv, @Kp, CURRENT_DATE, CURRENT_TIME, @Notrans)
                    """, new { Kv = vCode, Kp = kdPelClean, Notrans = notrans }, tx);
            }

            // Deduct redeemed points & add earned member points (sesuai FrmBayarPenjualan)
            int poinDidapat = 0;
            int totalPoinAkhir = 0;
            if (pelRow is not null && !kdPelClean.Equals("Tunai", StringComparison.OrdinalIgnoreCase))
            {
                int saldoAwal = Convert.ToInt32(pelRow.POIN ?? 0);
                if (req.PoinTukar > 0)
                {
                    await conn.ExecuteAsync(
                        "UPDATE PELANGGAN SET POIN = COALESCE(POIN, 0) - @P WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                        new { P = req.PoinTukar, Kp = kdPelClean }, tx);
                    saldoAwal -= req.PoinTukar;
                }

                if (Convert.ToInt32(pelRow.STPOIN ?? 0) == 1)
                {
                    if (Convert.ToInt32(seting.POIN_DARI_TOTALJUAL ?? 0) == 1)
                    {
                        decimal nomMin = Convert.ToDecimal(seting.POIN_NOMINAL ?? 0m);
                        int bonus = Convert.ToInt32(seting.POIN_BONUS ?? 0);
                        string op = Convert.ToString(seting.POIN_OP)?.Trim() ?? ">=";
                        if (nomMin > 0m && bonus > 0)
                        {
                            bool match = op switch
                            {
                                ">=" => totalJual >= nomMin,
                                ">" => totalJual > nomMin,
                                "=" => totalJual == nomMin,
                                _ => totalJual >= nomMin
                            };
                            if (match)
                                poinDidapat = op == ">=" ? (int)Math.Floor(totalJual / nomMin) * bonus : bonus;
                        }
                    }
                    else
                    {
                        poinDidapat = poinDariItem;
                    }

                    if (poinDidapat > 0)
                    {
                        await conn.ExecuteAsync(
                            "UPDATE PELANGGAN SET POIN = COALESCE(POIN, 0) + @P WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                            new { P = poinDidapat, Kp = kdPelClean }, tx);
                        saldoAwal += poinDidapat;
                    }
                }
                totalPoinAkhir = saldoAwal;
            }

            // Catat komisi karyawan (SimpanKomisi di FrmBayarPenjualan)
            var kar = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 TRIM(COALESCE(JNS_KOMISI, '')) AS JNS_KOMISI, COALESCE(KOMISI, 0) AS KOMISI FROM KARYAWAN WHERE UPPER(TRIM(KODE_KARYAWAN)) = UPPER(@Kd)",
                new { Kd = kodeKaryawan }, tx);
            if (kar is not null && Convert.ToDecimal(kar.KOMISI ?? 0m) > 0m)
            {
                string jnsKomisi = Convert.ToString(kar.JNS_KOMISI) ?? string.Empty;
                decimal rateKomisi = Convert.ToDecimal(kar.KOMISI);
                decimal nilaiKomisi = jnsKomisi.Contains('%') || jnsKomisi.Contains("Persen", StringComparison.OrdinalIgnoreCase)
                    ? Math.Round(totalJual * (rateKomisi / 100m), 2)
                    : rateKomisi;
                if (nilaiKomisi > 0m)
                {
                    await conn.ExecuteAsync("""
                        INSERT INTO POIN (POIN_ID, KODE_KARYAWAN, KODE_SUMBER, NOTRANS_SUMBER, TGL_TRANS, URAIAN, JML)
                        VALUES (@Pid, @KdKar, @Src, @No, CURRENT_DATE, @Ur, @Jml)
                        """, new
                    {
                        Pid = $"KM{DateTime.Now:yyMMddHHmmss}",
                        KdKar = kodeKaryawan,
                        Src = prefik,
                        No = notrans,
                        Ur = $"Komisi Penjualan {notrans}",
                        Jml = nilaiKomisi
                    }, tx);
                }
            }

            // Hapus pending transaksi otomatis bila berasal dari recall pending
            if (!string.IsNullOrWhiteSpace(req.PendingNotrans))
            {
                await conn.ExecuteAsync(
                    "DELETE FROM TRANS_PENDING WHERE UPPER(TRIM(NOTRANS)) = UPPER(@P)",
                    new { P = req.PendingNotrans.Trim() }, tx);
            }

            // Handle Credit Installments (membagi TotalKredit setelah dikurangi DP/voucher/kartu/poin; sisa pembulatan di cicilan terakhir)
            if (statusTerbayar == 0 && totalKredit > 0m && req.JmlCicilan > 0)
            {
                decimal perCicilan = Math.Round(totalKredit / req.JmlCicilan, 2);
                var baseDate = req.TglJatuhTempo ?? DateTime.Today.AddMonths(1);
                bool isWeekly = !string.IsNullOrWhiteSpace(req.JenisCicilan) &&
                                req.JenisCicilan.Contains("Minggu", StringComparison.OrdinalIgnoreCase);
                for (int i = 1; i <= req.JmlCicilan; i++)
                {
                    decimal termAmount = i == req.JmlCicilan
                        ? totalKredit - (perCicilan * (req.JmlCicilan - 1))
                        : perCicilan;
                    DateTime dueDate = isWeekly
                        ? baseDate.AddDays(7 * (i - 1)).Date
                        : baseDate.AddMonths(i - 1).Date;
                    await conn.ExecuteAsync("""
                        INSERT INTO TRANS_JUAL_CICILAN (NOTRANS, SETORANKE, TGLSETOR, JMLBAYAR, JMLTERBAYAR, TERBAYAR, KODE_KARYAWAN, NAMA_KARYAWAN)
                        VALUES (@Notrans, @Ke, @TglSetor, @Jml, 0, 0, @KdKar, @NmKar)
                        """, new
                    {
                        Notrans = notrans,
                        Ke = i,
                        TglSetor = dueDate,
                        Jml = termAmount,
                        KdKar = kodeKaryawan,
                        NmKar = namaKaryawan
                    }, tx);
                }
            }

            if (belowCostViolations.Count > 0 && hasSupervisorPrivilege && req.AllowBelowCostOverride)
            {
                await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans,
                    $"Override jual < HPP oleh {supervisorActor}: {string.Join("; ", belowCostViolations.Take(3))}", "Override");
            }

            if (ppnNominal > 0m)
            {
                await conn.ExecuteAsync("""
                    UPDATE OR INSERT INTO API_TRANS_JUAL_EXT (NOTRANS, PPN_PERSEN, PPN_NOMINAL, PEMBULATAN_NOMINAL, BIAYA_LAIN_MURNI)
                    VALUES (@No, @PpnPct, @PpnNom, @Rnd, @BiayaMurni)
                    MATCHING (NOTRANS)
                    """, new
                {
                    No = notrans,
                    PpnPct = configuredPpnPersen,
                    PpnNom = ppnNominal,
                    Rnd = roundingDiff,
                    BiayaMurni = req.BiayaLain
                }, tx);
            }

            MasterCatalogService.InvalidateGlobal();
            return new
            {
                Notrans = notrans,
                TotalTrans = totalJual,
                PpnPersen = configuredPpnPersen,
                PpnNominal = ppnNominal,
                PembulatanNominal = roundingDiff,
                TotalKredit = totalKredit,
                Dibayar = req.Dibayar,
                Kembalian = Math.Max(0, totalNonKredit - totalJual),
                ItemCount = quotes.Count,
                Periode = periode,
                Gudang = gudang,
                PoinDidapat = poinDidapat,
                TotalPoinPelanggan = totalPoinAkhir,
                GetVoucher = getVoucher == 1,
                GetVoucherKode = getVoucherKode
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
        string notrans = req.Notrans?.Trim() ?? string.Empty;

        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            if (string.IsNullOrWhiteSpace(notrans))
            {
                // Identik format KASIR.exe di TRANS_PENDING: TP + MMYYYY + 5 digit urut (contoh: TP12202600001)
                string prefix = $"TP{DateTime.Now:MMyyyy}";
                var lastNo = await conn.ExecuteScalarAsync<string?>(
                    "SELECT FIRST 1 TRIM(NOTRANS) FROM TRANS_PENDING WHERE UPPER(TRIM(NOTRANS)) STARTING WITH UPPER(@P) ORDER BY NOTRANS DESC",
                    new { P = prefix }, tx);
                int seq = 1;
                if (!string.IsNullOrWhiteSpace(lastNo) && lastNo.Length > prefix.Length && int.TryParse(lastNo[prefix.Length..], out int parsed))
                    seq = parsed + 1;
                notrans = $"{prefix}{seq:D5}";
            }

            await conn.ExecuteAsync("DELETE FROM TRANS_PENDING WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = notrans }, tx);
            var nextTid = await conn.ExecuteScalarAsync<int>("SELECT COALESCE(MAX(TID), 0) FROM TRANS_PENDING", transaction: tx);
            int urutan = 1;
            foreach (var item in req.Items)
            {
                var q = await _pricing.QuoteItemAsync(item.KodeBarang, item.Qty, req.KodePelanggan, item.SatuanJual)
                    ?? throw new KeyNotFoundException($"Barang '{item.KodeBarang}' tidak ditemukan.");
                decimal effectiveHrg = item.HargaJualOverride.HasValue && item.HargaJualOverride.Value > 0m
                    ? item.HargaJualOverride.Value
                    : q.HargaSatuan;
                decimal effectiveDisc = item.DiskonNominal > 0m
                    ? item.DiskonNominal
                    : (item.DiskonPersen > 0m
                        ? Math.Round(effectiveHrg * item.Qty * (item.DiskonPersen / 100m), 2)
                        : q.DiskonNominal);
                int qtyDasar = (int)Math.Round(item.Qty * Math.Max(1m, q.JmlKonversi), MidpointRounding.AwayFromZero);
                double hrgDasar = q.JmlKonversi > 1m ? (double)Math.Round(effectiveHrg / q.JmlKonversi, 2) : (double)effectiveHrg;
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_PENDING (
                        TID, NOTRANS, URUTAN, KODE_PELANGGAN, NAMA_PELANGGAN, CARA_BAYAR,
                        KODE_BARANG, NAMA_BARANG, QTY, DISKON, SATUAN, HRG, QTYJUAL, HRGJUAL, SATUANJUAL
                    ) VALUES (
                        @Tid, @No, @Ur, @Kp, @Np, @Cb,
                        @Kb, @Nb, @Qty, @Disc, @Sat, @Hrg, @QtyJual, @HrgJual, @SatJual
                    )
                    """, new
                {
                    Tid = ++nextTid,
                    No = notrans,
                    Ur = urutan++,
                    Kp = req.KodePelanggan ?? "Tunai",
                    Np = req.NamaPelanggan ?? "Tunai",
                    Cb = req.CaraBayar,
                    Kb = q.KodeBarang,
                    Nb = q.NamaBarang,
                    Qty = qtyDasar,
                    Disc = (int)Math.Round(effectiveDisc, MidpointRounding.AwayFromZero),
                    Sat = q.SatuanDasar,
                    Hrg = hrgDasar,
                    QtyJual = item.Qty,
                    HrgJual = (double)effectiveHrg,
                    SatJual = q.Satuan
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
            var refNoInput = req.NoRefPenjualan.Trim();
            var orig = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 * FROM TRANS_JUAL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N)", new { N = refNoInput }, tx)
                ?? throw new KeyNotFoundException($"Nota penjualan '{refNoInput}' tidak ditemukan.");
            var refNo = Convert.ToString(orig.NOTRANS)?.Trim() ?? refNoInput;

            var seting = await conn.QueryFirstAsync<dynamic>(
                "SELECT FIRST 1 TRIM(PREFIK_RETUR_JUAL) AS PREFIK, TRIM(GUDANG_PENJUALAN) AS GUDANG FROM SETING", transaction: tx);
            string prefik = PickNonEmpty("TR", Convert.ToString(seting.PREFIK));
            string gudang = PickNonEmpty("GD01", req.KodeGudang, Convert.ToString(seting.GUDANG));
            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx)
                ?? DateTime.Now.ToString("yyyyMM");

            var nextTid = await conn.ExecuteScalarAsync<long>("SELECT GEN_ID(GEN_TRANS_JUAL_ID, 1) FROM RDB$DATABASE", transaction: tx);
            DateTime tglRetur = (req.TglRetur ?? DateTime.Today).Date;
            string notrans = $"{prefik}{tglRetur:yyMMdd}{nextTid:D6}";

            decimal totalRetur = 0m;
            var details = new List<(string Kode, string Nama, string SatDasar, string SatJual, decimal HrgBeli, decimal HrgJualDasar, decimal HrgJual2, decimal QtyDasar, decimal QtyJual, int OrigUrutan)>();
            foreach (var it in req.Items)
            {
                if (it.Qty <= 0)
                    throw new ArgumentException($"Qty retur untuk '{it.KodeBarang}' harus lebih dari 0.");

                dynamic? d;
                if (it.Urutan.HasValue)
                {
                    d = await conn.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT FIRST 1 * FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) AND UPPER(TRIM(KODE_BARANG)) = UPPER(@K) AND URUTAN = @U",
                        new { N = refNo, K = it.KodeBarang.Trim(), U = it.Urutan.Value }, tx);
                }
                else if (!string.IsNullOrWhiteSpace(it.SatuanJual))
                {
                    d = await conn.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT FIRST 1 * FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) AND UPPER(TRIM(KODE_BARANG)) = UPPER(@K) AND UPPER(TRIM(SATUAN_JUAL)) = UPPER(@S) ORDER BY URUTAN",
                        new { N = refNo, K = it.KodeBarang.Trim(), S = it.SatuanJual.Trim() }, tx);
                }
                else
                {
                    d = await conn.QueryFirstOrDefaultAsync<dynamic>(
                        "SELECT FIRST 1 * FROM TRANS_JUAL_DETIL WHERE UPPER(TRIM(NOTRANS)) = UPPER(@N) AND UPPER(TRIM(KODE_BARANG)) = UPPER(@K) ORDER BY URUTAN",
                        new { N = refNo, K = it.KodeBarang.Trim() }, tx);
                }
                if (d is null)
                    throw new KeyNotFoundException($"Barang '{it.KodeBarang}' tidak ada pada nota '{refNo}'.");

                decimal qtyAsalDasar = Convert.ToDecimal(d.QTY ?? 0m);
                decimal qtyAsalJual = Convert.ToDecimal(d.QTY_JUAL ?? qtyAsalDasar);
                decimal konv = qtyAsalJual > 0m ? Math.Max(1m, qtyAsalDasar / qtyAsalJual) : 1m;
                decimal alreadyRetDasar = Convert.ToDecimal(d.JML_RETUR ?? 0m);
                decimal maxRetDasar = Math.Max(0m, qtyAsalDasar - alreadyRetDasar);
                decimal reqQtyDasar = it.Qty * konv;
                if (reqQtyDasar > maxRetDasar)
                    throw new InvalidOperationException($"Qty retur '{it.KodeBarang}' ({reqQtyDasar:0.##}) melebihi sisa yang dapat diretur ({maxRetDasar:0.##}).");

                decimal hrgJualDasar = Convert.ToDecimal(d.HRG_JUAL);
                decimal hrgJual2 = Convert.ToDecimal(d.HRG_JUAL2 ?? hrgJualDasar * konv);
                decimal hrgBeli = Convert.ToDecimal(d.HRG_BELI);
                string satDasar = Convert.ToString(d.SATUAN) ?? "PCS";
                string satJual = Convert.ToString(d.SATUAN_JUAL) ?? satDasar;
                int origUrutan = Convert.ToInt32(d.URUTAN ?? 1);

                totalRetur += hrgJual2 * it.Qty;
                details.Add((it.KodeBarang.Trim(), Convert.ToString(d.NAMA_BARANG) ?? it.KodeBarang, satDasar, satJual, hrgBeli, hrgJualDasar, hrgJual2, reqQtyDasar, it.Qty, origUrutan));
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
                    new { Qty = d.QtyDasar, Kb = d.Kode }, tx);

                // TJUAL=0 so TRANS_JUAL_DETIL_RELASI does NOT subtract stock; TRANS_JUAL_DETIL_UPDATE_STOK recalculates STOK_AKHIR.
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL_DETIL (NOTRANS, URUTAN, KODE_BARANG, NAMA_BARANG, HRG_BELI, SATUAN, HRG_JUAL, QTY, SATUAN_JUAL, HRG_JUAL2, QTY_JUAL, DISKON, JML_RETUR, SUBTOTAL, JENIS, KODE_GUDANG, TGL_JUAL, TJUAL)
                    VALUES (@No, @Ur, @Kb, @Nb, @Hb, @SatDasar, @HjDasar, @QtyDasar, @SatJual, @Hj2, @QtyJual, 0, @QtyDasar, @Sub, 0, @Gud, @Tgl, 0)
                    """, new { No = notrans, Ur = ur++, Kb = d.Kode, Nb = d.Nama, Hb = d.HrgBeli, SatDasar = d.SatDasar, HjDasar = d.HrgJualDasar, QtyDasar = d.QtyDasar, SatJual = d.SatJual, Hj2 = d.HrgJual2, QtyJual = d.QtyJual, Sub = d.HrgJual2 * d.QtyJual, Gud = gudang, Tgl = tglRetur }, tx);

                await conn.ExecuteAsync("""
                    UPDATE TRANS_JUAL_DETIL SET JML_RETUR = COALESCE(JML_RETUR, 0) + @Qty
                    WHERE UPPER(TRIM(NOTRANS)) = UPPER(@Ref) AND UPPER(TRIM(KODE_BARANG)) = UPPER(@Kb) AND URUTAN = @OrigUr
                    """, new { Qty = d.QtyDasar, Ref = refNo, Kb = d.Kode, OrigUr = d.OrigUrutan }, tx);

                await UpdateGudangStockAsync(conn, tx, periode, gudang, d.Kode, d.QtyDasar, 0);
                await InsertKartuStokAsync(conn, tx, periode, d.Kode, d.Nama, notrans, d.QtyDasar, 0);

                // Kembalikan stok komponen paket (BARANG_GABUNGAN) bila item retur adalah paket
                var comps = (await conn.QueryAsync<dynamic>("""
                    SELECT TRIM(g.KODE_BARANG) AS KODE_KOMPONEN, TRIM(COALESCE(b.NAMA_BARANG, g.KODE_BARANG)) AS NAMA_KOMPONEN, COALESCE(g.JML, 1) AS JML
                    FROM BARANG_GABUNGAN g
                    LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(g.KODE_BARANG)
                    WHERE TRIM(g.KODE_GABUNGAN) = @Kg
                    """, new { Kg = d.Kode }, tx)).ToList();
                foreach (var c in comps)
                {
                    string ck = Convert.ToString(c.KODE_KOMPONEN)?.Trim() ?? string.Empty;
                    string cn = Convert.ToString(c.NAMA_KOMPONEN)?.Trim() ?? ck;
                    decimal compQty = d.QtyDasar * Convert.ToDecimal(c.JML ?? 1m);
                    await conn.ExecuteAsync(
                        "UPDATE BARANG SET STOK_MASUK = COALESCE(STOK_MASUK, 0) + @Q, STOK_AKHIR = COALESCE(STOK_AWAL,0)+COALESCE(STOK_MASUK,0)+@Q-COALESCE(STOK_KELUAR,0)+COALESCE(STOK_OPNAME,0) WHERE TRIM(KODE_BARANG) = @K",
                        new { Q = compQty, K = ck }, tx);
                    await UpdateGudangStockAsync(conn, tx, periode, gudang, ck, compQty, 0);
                    await InsertKartuStokAsync(conn, tx, periode, ck, cn, notrans, compQty, 0);
                }

                stockUpdatedCount++;
            }

            decimal balanceAdjusted = 0m;
            if (origCreditUnpaid && settlement.Contains("Piutang", StringComparison.OrdinalIgnoreCase))
            {
                var unpaidTerms = (await conn.QueryAsync<dynamic>(
                    "SELECT SETORANKE, COALESCE(JMLBAYAR, 0) AS JMLBAYAR, COALESCE(JMLTERBAYAR, 0) AS JMLTERBAYAR, COALESCE(POTONGAN, 0) AS POTONGAN FROM TRANS_JUAL_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@Ref) AND COALESCE(TERBAYAR, 0) = 0 ORDER BY SETORANKE DESC",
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
                        "UPDATE TRANS_JUAL_CICILAN SET POTONGAN = @Pot, TERBAYAR = @Lunas, KETERANGAN = @Ket WHERE UPPER(TRIM(NOTRANS)) = UPPER(@Ref) AND SETORANKE = @Ke",
                        new { Pot = newPot, Lunas = lunas ? 1 : 0, Ket = $"[Retur {notrans}] {(req.Keterangan ?? "").Trim()}", Ref = refNo, Ke = ke }, tx);
                    remaining -= apply;
                    balanceAdjusted += apply;
                }

                var stillUnpaid = await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM TRANS_JUAL_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@Ref) AND COALESCE(TERBAYAR, 0) = 0",
                    new { Ref = refNo }, tx);
                if (stillUnpaid == 0 && unpaidTerms.Count > 0)
                    await conn.ExecuteAsync("UPDATE TRANS_JUAL SET STATUS_TERBAYAR = 1 WHERE UPPER(TRIM(NOTRANS)) = UPPER(@Ref)", new { Ref = refNo }, tx);
            }

            MasterCatalogService.InvalidateGlobal();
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
                Items = details.Select(d => new { KodeBarang = d.Kode, NamaBarang = d.Nama, Satuan = d.SatJual, Qty = d.QtyJual, Harga = d.HrgJual2, Subtotal = d.HrgJual2 * d.QtyJual }).ToList()
            };
        });
    }

    public async Task<object> PayReceivableAsync(string notrans, InstallmentPayRequest req, string kodeKaryawan, string namaKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            await PayReceivableInTransactionAsync(conn, tx, notrans, req, kodeKaryawan, namaKaryawan, req.AutoPostToCashBook, req.CashBookGroup));
    }

    public async Task<object> BatchPayReceivablesAsync(BatchReceivablePayRequest req, string kodeKaryawan, string namaKaryawan)
    {
        if (req.Items is null || req.Items.Count == 0)
            throw new ArgumentException("Daftar pembayaran piutang tidak boleh kosong.");

        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var results = new List<object>();
            decimal totalBayar = 0m, totalPotongan = 0m, totalDenda = 0m;
            var notransSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string firstCara = "Tunai";
            DateTime firstTgl = DateTime.Today;

            foreach (var item in req.Items)
            {
                if (item.JmlBayar <= 0m && item.Potongan <= 0m) continue;
                firstCara = string.IsNullOrWhiteSpace(item.CaraBayar) ? firstCara : item.CaraBayar.Trim();
                if (item.TglBayar.HasValue) firstTgl = item.TglBayar.Value.Date;

                var singleReq = new InstallmentPayRequest
                {
                    SetoranKe = item.SetoranKe,
                    JmlBayar = item.JmlBayar,
                    Potongan = item.Potongan,
                    Denda = item.Denda,
                    CaraBayar = item.CaraBayar,
                    TglBayar = item.TglBayar,
                    KodeBank = item.KodeBank,
                    NoRef = item.NoRef,
                    Keterangan = item.Keterangan,
                    AutoPostToCashBook = false
                };
                var res = await PayReceivableInTransactionAsync(conn, tx, item.Notrans, singleReq, kodeKaryawan, namaKaryawan, false, null);
                results.Add(res);
                notransSet.Add(item.Notrans.Trim());
                totalBayar += item.JmlBayar;
                totalPotongan += item.Potongan;
                totalDenda += item.Denda;
            }

            if (results.Count == 0)
                throw new ArgumentException("Tidak ada nominal pembayaran atau potongan yang valid.");

            string? cashNotrans = null;
            if (req.AutoPostToCashBook && totalBayar > 0m)
            {
                int? aktifKasRaw = await conn.ExecuteScalarAsync<int?>("SELECT FIRST 1 COALESCE(AKTIFKAS, 1) FROM SETING", transaction: tx);
                if (!aktifKasRaw.HasValue || aktifKasRaw.Value != 0)
                {
                    string cashGroup = PettyCashLedgerHelper.ResolveDefaultCashGroup(req.CashBookGroup, firstCara);
                    string refJoined = string.Join(", ", notransSet.Take(4)) + (notransSet.Count > 4 ? $" (+{notransSet.Count - 4})" : "");
                    var (_, pcNo) = await PettyCashLedgerHelper.InsertEntryAsync(
                        conn, tx,
                        cashGroup, "Masuk", totalBayar,
                        $"Pembayaran Piutang ({firstCara}) · Nota: {refJoined}",
                        kodeKaryawan, namaKaryawan,
                        tgl: firstTgl,
                        noInvoice: notransSet.FirstOrDefault(),
                        jenisBiaya: "Pembayaran Piutang");
                    cashNotrans = pcNo;
                }
            }

            return new
            {
                Count = results.Count,
                TotalBayar = totalBayar,
                TotalPotongan = totalPotongan,
                TotalDenda = totalDenda,
                CashBookNotrans = cashNotrans,
                Results = results
            };
        });
    }

    private static async Task<object> PayReceivableInTransactionAsync(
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
        if (req.JmlBayar <= 0m && req.Potongan <= 0m)
            throw new ArgumentException("Nominal pembayaran atau potongan harus lebih dari 0.");

        var no = notrans.Trim();
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT FIRST 1 TRIM(NOTRANS) AS NOTRANS, SETORANKE, COALESCE(JMLBAYAR, 0) AS JMLBAYAR, COALESCE(JMLTERBAYAR, 0) AS JMLTERBAYAR, COALESCE(POTONGAN, 0) AS POTONGAN, COALESCE(DENDA, 0) AS DENDA, COALESCE(TERBAYAR, 0) AS TERBAYAR, KETERANGAN FROM TRANS_JUAL_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND SETORANKE = @Ke",
            new { No = no, Ke = req.SetoranKe }, tx)
            ?? throw new KeyNotFoundException($"Jadwal cicilan ke-{req.SetoranKe} untuk nota '{no}' tidak ditemukan.");
        no = Convert.ToString(row.NOTRANS)?.Trim() ?? no;

        if (Convert.ToInt32(row.TERBAYAR ?? 0) == 1)
            throw new InvalidOperationException($"Cicilan ke-{req.SetoranKe} untuk nota '{no}' sudah lunas.");

        decimal tagihan = Convert.ToDecimal(row.JMLBAYAR ?? 0m);
        decimal prevBayar = Convert.ToDecimal(row.JMLTERBAYAR ?? 0m);
        decimal prevPot = Convert.ToDecimal(row.POTONGAN ?? 0m);
        decimal prevDenda = Convert.ToDecimal(row.DENDA ?? 0m);

        decimal newBayar = prevBayar + req.JmlBayar;
        decimal newPot = prevPot + req.Potongan;
        decimal newDenda = prevDenda + req.Denda;
        decimal totalKewajiban = tagihan + newDenda;
        decimal maxTambahan = Math.Max(0m, totalKewajiban - (prevBayar + prevPot));
        if ((req.JmlBayar + req.Potongan) > maxTambahan + 0.01m)
            throw new ArgumentException($"Pembayaran + potongan (Rp {(req.JmlBayar + req.Potongan):N0}) melebihi sisa kewajiban termin #{req.SetoranKe} (Rp {maxTambahan:N0}).");

        bool terminLunas = (newBayar + newPot) >= totalKewajiban;
        DateTime tglBayar = (req.TglBayar ?? DateTime.Today).Date;
        string cara = string.IsNullOrWhiteSpace(req.CaraBayar) ? "Tunai" : req.CaraBayar.Trim();

        var metaParts = new List<string> { cara };
        if (!string.IsNullOrWhiteSpace(req.KodeBank)) metaParts.Add(req.KodeBank.Trim());
        if (!string.IsNullOrWhiteSpace(req.NoRef)) metaParts.Add($"Ref:{req.NoRef.Trim()}");
        string prefix = $"[{string.Join(" | ", metaParts)}] ";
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
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND SETORANKE = @Ke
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
            "SELECT COUNT(*) FROM TRANS_JUAL_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No) AND COALESCE(TERBAYAR, 0) = 0",
            new { No = no }, tx);

        await conn.ExecuteAsync("""
            UPDATE TRANS_JUAL
            SET JML_BAYAR = COALESCE(JML_BAYAR, 0) + @Bayar,
                STATUS_TERBAYAR = CASE WHEN @Unpaid = 0 THEN 1 ELSE COALESCE(STATUS_TERBAYAR, 0) END
            WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)
            """, new { Bayar = req.JmlBayar, Unpaid = unpaid, No = no }, tx);

        var sisaPiutang = await conn.ExecuteScalarAsync<decimal?>(
            "SELECT COALESCE(SUM(CASE WHEN COALESCE(TERBAYAR, 0) = 1 THEN 0 ELSE CASE WHEN ((COALESCE(JMLBAYAR, 0) + COALESCE(DENDA, 0)) - COALESCE(JMLTERBAYAR, 0) - COALESCE(POTONGAN, 0)) > 0 THEN ((COALESCE(JMLBAYAR, 0) + COALESCE(DENDA, 0)) - COALESCE(JMLTERBAYAR, 0) - COALESCE(POTONGAN, 0)) ELSE 0 END END), 0) FROM TRANS_JUAL_CICILAN WHERE UPPER(TRIM(NOTRANS)) = UPPER(@No)",
            new { No = no }, tx) ?? 0m;

        string? cashNotrans = null;
        if (autoPostCashBook && req.JmlBayar > 0m)
        {
            int? aktifKasRaw = await conn.ExecuteScalarAsync<int?>("SELECT FIRST 1 COALESCE(AKTIFKAS, 1) FROM SETING", transaction: tx);
            if (!aktifKasRaw.HasValue || aktifKasRaw.Value != 0)
            {
                string cashGroup = PettyCashLedgerHelper.ResolveDefaultCashGroup(cashBookGroup, cara);
                var (_, pcNo) = await PettyCashLedgerHelper.InsertEntryAsync(
                    conn, tx,
                    cashGroup, "Masuk", req.JmlBayar,
                    $"Pembayaran Piutang #{req.SetoranKe} {no} ({cara})",
                    kodeKaryawan, namaKaryawan,
                    tgl: tglBayar,
                    noInvoice: no,
                    jenisBiaya: "Pembayaran Piutang");
                cashNotrans = pcNo;
            }
        }

        decimal sisaTermin = terminLunas ? 0m : Math.Max(0m, totalKewajiban - newBayar - newPot);
        await UserLogService.WriteAsync(conn, tx, kodeKaryawan, no,
            $"Bayar Cicilan #{req.SetoranKe} {no} Rp {req.JmlBayar:N0} ({cara})", "UPDATE");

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
            CaraBayar = cara,
            CashBookNotrans = cashNotrans
        };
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

            var seting = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 TRIM(GUDANG_PENJUALAN) AS GUDANG_PENJUALAN, COALESCE(IJIN_STOKMIN, 1) AS IJIN_STOKMIN FROM SETING",
                transaction: tx);
            string? defaultGudang = Convert.ToString(seting?.GUDANG_PENJUALAN)?.Trim();
            if (string.IsNullOrEmpty(defaultGudang)) defaultGudang = "GD01";
            int ijinStokMin = Convert.ToInt32(seting?.IJIN_STOKMIN ?? 1);

            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            var gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? defaultGudang : req.KodeGudang.Trim();
            string notrans = await MasterCodeGenerator.ComputeNextPointRedeemCodeAsync(conn, tx);
            decimal totalNilai = req.Items.Sum(x => x.Nilai * x.Jml);

            await conn.ExecuteAsync("""
                INSERT INTO PELANGGAN_TUKAR_POIN (NOTRANS, KODE_PELANGGAN, TGL, JAM, KODE_KARYAWAN, TOTAL_NILAI, TOTAL_POIN, KETERANGAN)
                VALUES (@No, @Kp, CURRENT_DATE, CURRENT_TIME, @KdKar, @Nilai, @Poin, @Ket)
                """, new { No = notrans, Kp = kp, KdKar = kodeKaryawan, Nilai = totalNilai, Poin = totalPoin, Ket = req.Keterangan ?? "" }, tx);

            int ur = 1;
            foreach (var it in req.Items)
            {
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR FROM BARANG WHERE TRIM(KODE_BARANG) = @K",
                    new { K = it.KodeBarang.Trim() }, tx);
                string nm = Convert.ToString(brg?.NAMA_BARANG) ?? it.KodeBarang;
                decimal stok = Convert.ToDecimal(brg?.STOK_AKHIR ?? 0m);
                if (ijinStokMin == 0 && stok < it.Jml)
                    throw new InvalidOperationException($"Stok barang tukar poin '{nm}' tidak mencukupi (tersedia {stok:0.##}).");

                await conn.ExecuteAsync("""
                    INSERT INTO PELANGGAN_TUKAR_POIN_DETIL (NOTRANS, URUT, KODE_BARANG, POIN_TUKAR, JML, NILAI, SUBTOTAL)
                    VALUES (@No, @Ur, @Kb, @Pt, @Jml, @Nil, @Sub)
                    """, new { No = notrans, Ur = ur++, Kb = it.KodeBarang.Trim(), Pt = it.PoinTukar, Jml = it.Jml, Nil = it.Nilai, Sub = it.Nilai * it.Jml }, tx);

                await conn.ExecuteAsync("UPDATE BARANG SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Q, STOK_AKHIR = COALESCE(STOK_AWAL,0)+COALESCE(STOK_MASUK,0)-(COALESCE(STOK_KELUAR,0)+@Q)+COALESCE(STOK_OPNAME,0) WHERE TRIM(KODE_BARANG) = @K",
                    new { Q = it.Jml, K = it.KodeBarang.Trim() }, tx);
                await UpdateGudangStockAsync(conn, tx, periode, gudang, it.KodeBarang.Trim(), 0, it.Jml);
                await InsertKartuStokAsync(conn, tx, periode, it.KodeBarang.Trim(), nm, notrans, 0, it.Jml);
            }

            await conn.ExecuteAsync("UPDATE PELANGGAN SET POIN = COALESCE(POIN, 0) - @P WHERE UPPER(TRIM(KODE_PELANGGAN)) = UPPER(@Kp)",
                new { P = totalPoin, Kp = kp }, tx);
            await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans, $"Tukar Poin Pelanggan {kp} ({totalPoin} poin)", "Insert");
            MasterCatalogService.InvalidateGlobal();

            return new { Notrans = notrans, TotalPoin = totalPoin, SisaPoin = saldoPoin - totalPoin };
        });
    }

    public async Task<object> GiveGiftAsync(PointOrGiftRedeemRequest req, string kodeKaryawan)
    {
        return await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            var seting = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT FIRST 1 TRIM(GUDANG_PENJUALAN) AS GUDANG_PENJUALAN, COALESCE(IJIN_STOKMIN, 1) AS IJIN_STOKMIN FROM SETING",
                transaction: tx);
            string? defaultGudang = Convert.ToString(seting?.GUDANG_PENJUALAN)?.Trim();
            if (string.IsNullOrEmpty(defaultGudang)) defaultGudang = "GD01";
            int ijinStokMin = Convert.ToInt32(seting?.IJIN_STOKMIN ?? 1);

            var periode = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_PERIODE) FROM PERIODE WHERE AKTIF = 1", transaction: tx) ?? DateTime.Now.ToString("yyyyMM");
            var gudang = string.IsNullOrWhiteSpace(req.KodeGudang) ? defaultGudang : req.KodeGudang.Trim();
            string notrans = await MasterCodeGenerator.ComputeNextMemberGiftCodeAsync(conn, tx);
            decimal total = req.Items.Sum(x => x.Nilai * x.Jml);

            await conn.ExecuteAsync("""
                INSERT INTO PELANGGAN_HADIAH (NOTRANS, KODE_PELANGGAN, TGL, JAM, KODE_KARYAWAN, TOTAL, KETERANGAN)
                VALUES (@No, @Kp, CURRENT_DATE, CURRENT_TIME, @KdKar, @Tot, @Ket)
                """, new { No = notrans, Kp = req.KodePelanggan.Trim(), KdKar = kodeKaryawan, Tot = total, Ket = req.Keterangan ?? "" }, tx);

            int ur = 1;
            foreach (var it in req.Items)
            {
                var brg = await conn.QueryFirstOrDefaultAsync<dynamic>(
                    "SELECT FIRST 1 TRIM(NAMA_BARANG) AS NAMA_BARANG, COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR FROM BARANG WHERE TRIM(KODE_BARANG) = @K",
                    new { K = it.KodeBarang.Trim() }, tx);
                string nm = Convert.ToString(brg?.NAMA_BARANG) ?? it.KodeBarang;
                decimal stok = Convert.ToDecimal(brg?.STOK_AKHIR ?? 0m);
                if (ijinStokMin == 0 && stok < it.Jml)
                    throw new InvalidOperationException($"Stok barang hadiah '{nm}' tidak mencukupi (tersedia {stok:0.##}).");

                await conn.ExecuteAsync("""
                    INSERT INTO PELANGGAN_HADIAH_DETIL (NOTRANS, URUT, KODE_BARANG, JML, NILAI, SUBTOTAL)
                    VALUES (@No, @Ur, @Kb, @Jml, @Nil, @Sub)
                    """, new { No = notrans, Ur = ur++, Kb = it.KodeBarang.Trim(), Jml = (int)it.Jml, Nil = it.Nilai, Sub = it.Nilai * it.Jml }, tx);

                await conn.ExecuteAsync("UPDATE BARANG SET STOK_KELUAR = COALESCE(STOK_KELUAR, 0) + @Q, STOK_AKHIR = COALESCE(STOK_AWAL,0)+COALESCE(STOK_MASUK,0)-(COALESCE(STOK_KELUAR,0)+@Q)+COALESCE(STOK_OPNAME,0) WHERE TRIM(KODE_BARANG) = @K",
                    new { Q = it.Jml, K = it.KodeBarang.Trim() }, tx);
                await UpdateGudangStockAsync(conn, tx, periode, gudang, it.KodeBarang.Trim(), 0, it.Jml);
                await InsertKartuStokAsync(conn, tx, periode, it.KodeBarang.Trim(), nm, notrans, 0, it.Jml);
            }
            await UserLogService.WriteAsync(conn, tx, kodeKaryawan, notrans, $"Pemberian Hadiah Pelanggan {req.KodePelanggan.Trim()}", "Insert");
            MasterCatalogService.InvalidateGlobal();
            return new { Notrans = notrans, Total = total };
        });
    }
}


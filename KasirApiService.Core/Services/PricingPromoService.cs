using Dapper;
using KasirApiService.Core.Config;
using KasirApiService.Core.Data;

namespace KasirApiService.Core.Services;

public sealed class ItemWholesaleTierQuoteDto
{
    public int Tier { get; set; }
    public int MinQty { get; set; }
    public int MaxQty { get; set; }
    public decimal Harga { get; set; }
}

public sealed class ItemPriceQuote
{
    public string KodeBarang { get; set; } = string.Empty;
    public string NamaBarang { get; set; } = string.Empty;
    public string SatuanDasar { get; set; } = string.Empty;
    public string Satuan { get; set; } = string.Empty;
    public decimal JmlKonversi { get; set; } = 1m;
    public decimal Qty { get; set; }
    public decimal HargaBeli { get; set; }
    public decimal HargaSatuan { get; set; }
    public decimal DiskonPersen { get; set; }
    public decimal DiskonNominal { get; set; }
    public decimal Subtotal { get; set; }
    public decimal StokAkhir { get; set; }
    public int PoinItem { get; set; }
    public int StPoinItem { get; set; }
    public int DptVoucher { get; set; } = 1;
    public string SumberHarga { get; set; } = "Normal";
    public string? KodeBarangBonus { get; set; }
    public string? NamaBarangBonus { get; set; }
    public decimal BonusHarga { get; set; }
    public string? ImageUrl { get; set; }
    public List<ItemWholesaleTierQuoteDto> WholesaleTiers { get; set; } = [];
}

public sealed class CartTotalPromoResult
{
    public string KodePromo { get; set; } = string.Empty;
    public string Operator { get; set; } = ">=";
    public decimal NominalMinimal { get; set; }
    public decimal PotonganPersen { get; set; }
    public string? KodeBarangBonus { get; set; }
    public string? NamaBarangBonus { get; set; }
}

public sealed class PricingPromoService
{
    private readonly IFirebirdDbFactory _db;
    private readonly IExtendedSettingsProvider? _extSettings;

    public PricingPromoService(IFirebirdDbFactory db, IExtendedSettingsProvider? extSettings = null)
    {
        _db = db;
        _extSettings = extSettings;
    }

    public async Task<ItemPriceQuote?> QuoteItemAsync(string kodeOrBarcode, decimal qty = 1, string? kodePelanggan = null, string? satuanJual = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var keyClean = kodeOrBarcode.Trim();
        string? autoSatuanFromBarcode = null;
        bool aktifMultiSatuan = _extSettings is null || _extSettings.GetBool("aktifMultiSatuan", true);
        bool tampilHrgGrosir = _extSettings?.GetBool("tampilHrgGrosir", false) ?? false;

        var item = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(NAMA_BARANG) AS NAMA_BARANG,
                TRIM(SATUAN) AS SATUAN,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                COALESCE(POIN, 0) AS POIN,
                COALESCE(STPOIN, 0) AS STPOIN,
                COALESCE(DPT_VOUCHER, 1) AS DPT_VOUCHER,
                COALESCE(MARGIN1, 0) AS MARGIN1, COALESCE(MARGIN2, 0) AS MARGIN2,
                COALESCE(MARGIN3, 0) AS MARGIN3, COALESCE(MARGIN4, 0) AS MARGIN4,
                COALESCE(MARGIN5, 0) AS MARGIN5,
                COALESCE(LEVELHRG1, 0) AS LEVELHRG1, COALESCE(LEVELHRG2, 0) AS LEVELHRG2,
                COALESCE(LEVELHRG3, 0) AS LEVELHRG3, COALESCE(LEVELHRG4, 0) AS LEVELHRG4,
                COALESCE(LEVELHRG5, 0) AS LEVELHRG5,
                COALESCE(HTINGKAT1MIN, 0) AS T1MIN, COALESCE(HTINGKAT1MAX, 0) AS T1MAX, COALESCE(HRGTINGKAT1, 0) AS T1HRG,
                COALESCE(HTINGKAT2MIN, 0) AS T2MIN, COALESCE(HTINGKAT2MAX, 0) AS T2MAX, COALESCE(HRGTINGKAT2, 0) AS T2HRG,
                COALESCE(HTINGKAT3MIN, 0) AS T3MIN, COALESCE(HTINGKAT3MAX, 0) AS T3MAX, COALESCE(HRGTINGKAT3, 0) AS T3HRG,
                COALESCE(HTINGKAT4MIN, 0) AS T4MIN, COALESCE(HTINGKAT4MAX, 0) AS T4MAX, COALESCE(HRGTINGKAT4, 0) AS T4HRG,
                COALESCE(HTINGKAT5MIN, 0) AS T5MIN, COALESCE(HTINGKAT5MAX, 0) AS T5MAX, COALESCE(HRGTINGKAT5, 0) AS T5HRG
            FROM BARANG
            WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Key)
               OR UPPER(TRIM(BARCODE)) = UPPER(@Key)
               OR UPPER(TRIM(BARCODE2)) = UPPER(@Key)
            """, new { Key = keyClean });

        if (item is null)
        {
            // Fallback 1: cek barcode multi-satuan di KONVERSI_SATUAN.SBARCODE (hanya bila aktifMultiSatuan)
            dynamic? unitMatch = aktifMultiSatuan
                ? await conn.QueryFirstOrDefaultAsync<dynamic>("""
                    SELECT FIRST 1 TRIM(KODE_BARANG) AS KODE_BARANG, TRIM(KODE_SATUAN) AS KODE_SATUAN
                    FROM KONVERSI_SATUAN
                    WHERE UPPER(TRIM(SBARCODE)) = UPPER(@Key)
                    """, new { Key = keyClean })
                : null;
            if (unitMatch is not null)
            {
                autoSatuanFromBarcode = Convert.ToString(unitMatch.KODE_SATUAN)?.Trim();
                item = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                    SELECT FIRST 1
                        TRIM(KODE_BARANG) AS KODE_BARANG,
                        TRIM(NAMA_BARANG) AS NAMA_BARANG,
                        TRIM(SATUAN) AS SATUAN,
                        COALESCE(HRG_BELI, 0) AS HRG_BELI,
                        COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                        COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                        COALESCE(POIN, 0) AS POIN,
                        COALESCE(STPOIN, 0) AS STPOIN,
                        COALESCE(DPT_VOUCHER, 1) AS DPT_VOUCHER,
                        COALESCE(MARGIN1, 0) AS MARGIN1, COALESCE(MARGIN2, 0) AS MARGIN2,
                        COALESCE(MARGIN3, 0) AS MARGIN3, COALESCE(MARGIN4, 0) AS MARGIN4,
                        COALESCE(MARGIN5, 0) AS MARGIN5,
                        COALESCE(LEVELHRG1, 0) AS LEVELHRG1, COALESCE(LEVELHRG2, 0) AS LEVELHRG2,
                        COALESCE(LEVELHRG3, 0) AS LEVELHRG3, COALESCE(LEVELHRG4, 0) AS LEVELHRG4,
                        COALESCE(LEVELHRG5, 0) AS LEVELHRG5,
                        COALESCE(HTINGKAT1MIN, 0) AS T1MIN, COALESCE(HTINGKAT1MAX, 0) AS T1MAX, COALESCE(HRGTINGKAT1, 0) AS T1HRG,
                        COALESCE(HTINGKAT2MIN, 0) AS T2MIN, COALESCE(HTINGKAT2MAX, 0) AS T2MAX, COALESCE(HRGTINGKAT2, 0) AS T2HRG,
                        COALESCE(HTINGKAT3MIN, 0) AS T3MIN, COALESCE(HTINGKAT3MAX, 0) AS T3MAX, COALESCE(HRGTINGKAT3, 0) AS T3HRG,
                        COALESCE(HTINGKAT4MIN, 0) AS T4MIN, COALESCE(HTINGKAT4MAX, 0) AS T4MAX, COALESCE(HRGTINGKAT4, 0) AS T4HRG,
                        COALESCE(HTINGKAT5MIN, 0) AS T5MIN, COALESCE(HTINGKAT5MAX, 0) AS T5MAX, COALESCE(HRGTINGKAT5, 0) AS T5HRG
                    FROM BARANG
                    WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@Kd)
                    """, new { Kd = Convert.ToString(unitMatch.KODE_BARANG)?.Trim() });
            }
            // Fallback 2: barcode timbangan EAN-13 (prefix 20/21 + PLU 5 digit + berat gram 5 digit + check)
            else if (TryParseScaleBarcode(keyClean, out var plu5, out var pluTrim, out decimal weightKg))
            {
                item = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                    SELECT FIRST 1
                        TRIM(KODE_BARANG) AS KODE_BARANG,
                        TRIM(NAMA_BARANG) AS NAMA_BARANG,
                        TRIM(SATUAN) AS SATUAN,
                        COALESCE(HRG_BELI, 0) AS HRG_BELI,
                        COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
                        COALESCE(STOK_AKHIR, 0) AS STOK_AKHIR,
                        COALESCE(POIN, 0) AS POIN,
                        COALESCE(STPOIN, 0) AS STPOIN,
                        COALESCE(DPT_VOUCHER, 1) AS DPT_VOUCHER,
                        COALESCE(MARGIN1, 0) AS MARGIN1, COALESCE(MARGIN2, 0) AS MARGIN2,
                        COALESCE(MARGIN3, 0) AS MARGIN3, COALESCE(MARGIN4, 0) AS MARGIN4,
                        COALESCE(MARGIN5, 0) AS MARGIN5,
                        COALESCE(LEVELHRG1, 0) AS LEVELHRG1, COALESCE(LEVELHRG2, 0) AS LEVELHRG2,
                        COALESCE(LEVELHRG3, 0) AS LEVELHRG3, COALESCE(LEVELHRG4, 0) AS LEVELHRG4,
                        COALESCE(LEVELHRG5, 0) AS LEVELHRG5,
                        COALESCE(HTINGKAT1MIN, 0) AS T1MIN, COALESCE(HTINGKAT1MAX, 0) AS T1MAX, COALESCE(HRGTINGKAT1, 0) AS T1HRG,
                        COALESCE(HTINGKAT2MIN, 0) AS T2MIN, COALESCE(HTINGKAT2MAX, 0) AS T2MAX, COALESCE(HRGTINGKAT2, 0) AS T2HRG,
                        COALESCE(HTINGKAT3MIN, 0) AS T3MIN, COALESCE(HTINGKAT3MAX, 0) AS T3MAX, COALESCE(HRGTINGKAT3, 0) AS T3HRG,
                        COALESCE(HTINGKAT4MIN, 0) AS T4MIN, COALESCE(HTINGKAT4MAX, 0) AS T4MAX, COALESCE(HRGTINGKAT4, 0) AS T4HRG,
                        COALESCE(HTINGKAT5MIN, 0) AS T5MIN, COALESCE(HTINGKAT5MAX, 0) AS T5MAX, COALESCE(HRGTINGKAT5, 0) AS T5HRG
                    FROM BARANG
                    WHERE UPPER(TRIM(KODE_BARANG)) IN (UPPER(@Plu5), UPPER(@PluTrim))
                       OR UPPER(TRIM(BARCODE)) IN (UPPER(@Plu5), UPPER(@PluTrim))
                    """, new { Plu5 = plu5, PluTrim = pluTrim });
                if (item is not null && qty == 1m && weightKg > 0m)
                    qty = weightKg;
            }
            if (item is null) return null;
        }

        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                COALESCE(AKTIF_PROMO, 1) AS AKTIF_PROMO,
                COALESCE(AKTIF_LEVEL, 1) AS AKTIF_LEVEL,
                COALESCE(HRGLEVELDGNPERSEN, 0) AS HRGLEVELDGNPERSEN
            FROM SETING
            """);
        bool aktifPromo = seting is null || Convert.ToInt32(seting.AKTIF_PROMO ?? 1) == 1;
        bool aktifLevel = seting is null || Convert.ToInt32(seting.AKTIF_LEVEL ?? 1) == 1;
        bool hrgLevelDgnPersen = seting is not null && Convert.ToInt32(seting.HRGLEVELDGNPERSEN ?? 0) == 1;

        string kodeBarang = item.KODE_BARANG;
        string satuanDasar = Convert.ToString(item.SATUAN)?.Trim() ?? "PCS";
        string effectiveSatuan = !aktifMultiSatuan
            ? satuanDasar
            : (!string.IsNullOrWhiteSpace(satuanJual)
                ? satuanJual.Trim()
                : (!string.IsNullOrWhiteSpace(autoSatuanFromBarcode) ? autoSatuanFromBarcode! : satuanDasar));
        decimal jmlKonversi = 1m;
        decimal harga = Convert.ToDecimal(item.HRG_JUAL);
        string sumber = "Normal";

        // 1. Multi-satuan conversion check
        if (aktifMultiSatuan && !string.Equals(effectiveSatuan, satuanDasar, StringComparison.OrdinalIgnoreCase))
        {
            var conv = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                SELECT FIRST 1 COALESCE(JML_KONVERSI, 1) AS JML_KONVERSI, COALESCE(HRG_PERSATUAN, 0) AS HRG_PERSATUAN
                FROM KONVERSI_SATUAN
                WHERE TRIM(KODE_BARANG) = @Kode AND UPPER(TRIM(KODE_SATUAN)) = UPPER(@Sat)
                """, new { Kode = kodeBarang, Sat = effectiveSatuan });
            if (conv is not null)
            {
                decimal k = Convert.ToDecimal(conv.JML_KONVERSI ?? 1m);
                if (k > 0m) jmlKonversi = k;
                decimal hp = Convert.ToDecimal(conv.HRG_PERSATUAN ?? 0m);
                if (hp > 0m)
                {
                    harga = hp * jmlKonversi;
                    sumber = $"Satuan:{effectiveSatuan}";
                }
                else
                {
                    harga = Convert.ToDecimal(item.HRG_JUAL) * jmlKonversi;
                    sumber = $"Satuan:{effectiveSatuan}";
                }
            }
        }

        // 2. Customer level price (only when SETING.AKTIF_LEVEL = 1 and selling in base unit)
        if (aktifLevel && jmlKonversi == 1m && !string.IsNullOrWhiteSpace(kodePelanggan) && !string.Equals(kodePelanggan, "Tunai", StringComparison.OrdinalIgnoreCase))
        {
            var rawPlevel = await conn.ExecuteScalarAsync<string?>(
                "SELECT FIRST 1 TRIM(PLEVEL) FROM PELANGGAN WHERE TRIM(KODE_PELANGGAN) = @Kd",
                new { Kd = kodePelanggan.Trim() });
            int plevel = 0;
            if (!string.IsNullOrWhiteSpace(rawPlevel))
            {
                var digits = new string(rawPlevel.Where(char.IsDigit).ToArray());
                int.TryParse(digits, out plevel);
            }
            if (plevel is >= 1 and <= 5)
            {
                decimal lvlPrice = plevel switch
                {
                    1 => Convert.ToDecimal(item.LEVELHRG1),
                    2 => Convert.ToDecimal(item.LEVELHRG2),
                    3 => Convert.ToDecimal(item.LEVELHRG3),
                    4 => Convert.ToDecimal(item.LEVELHRG4),
                    5 => Convert.ToDecimal(item.LEVELHRG5),
                    _ => 0m
                };
                if (lvlPrice <= 0m && hrgLevelDgnPersen)
                {
                    decimal discPct = plevel switch
                    {
                        1 => Convert.ToDecimal(item.MARGIN1),
                        2 => Convert.ToDecimal(item.MARGIN2),
                        3 => Convert.ToDecimal(item.MARGIN3),
                        4 => Convert.ToDecimal(item.MARGIN4),
                        5 => Convert.ToDecimal(item.MARGIN5),
                        _ => 0m
                    };
                    if (discPct > 0m)
                        lvlPrice = Math.Round(harga - (harga * discPct / 100m), 2, MidpointRounding.AwayFromZero);
                }
                if (lvlPrice > 0)
                {
                    harga = lvlPrice;
                    sumber = $"LevelMember:{plevel}";
                }
            }
        }

        // 3. Tiered wholesale price (HRGTINGKAT1..5, base unit)
        bool aktifHargaBertingkat = _extSettings is null || _extSettings.GetBool("aktifHargaBertingkat", true);
        var wholesaleTiers = new List<ItemWholesaleTierQuoteDto>();
        var tiers = new (decimal min, decimal max, decimal price, int idx)[]
        {
            (Convert.ToDecimal(item.T1MIN), Convert.ToDecimal(item.T1MAX), Convert.ToDecimal(item.T1HRG), 1),
            (Convert.ToDecimal(item.T2MIN), Convert.ToDecimal(item.T2MAX), Convert.ToDecimal(item.T2HRG), 2),
            (Convert.ToDecimal(item.T3MIN), Convert.ToDecimal(item.T3MAX), Convert.ToDecimal(item.T3HRG), 3),
            (Convert.ToDecimal(item.T4MIN), Convert.ToDecimal(item.T4MAX), Convert.ToDecimal(item.T4HRG), 4),
            (Convert.ToDecimal(item.T5MIN), Convert.ToDecimal(item.T5MAX), Convert.ToDecimal(item.T5HRG), 5),
        };
        foreach (var (min, max, price, idx) in tiers)
        {
            if (price > 0m)
            {
                wholesaleTiers.Add(new ItemWholesaleTierQuoteDto
                {
                    Tier = idx,
                    MinQty = (int)min,
                    MaxQty = (int)max,
                    Harga = price
                });
            }
        }
        if (aktifHargaBertingkat && jmlKonversi == 1m)
        {
            foreach (var (min, max, price, idx) in tiers)
            {
                if (price > 0 && qty >= min && (max <= 0 || qty <= max))
                {
                    harga = price;
                    sumber = $"GrosirTingkat:{idx}";
                    break;
                }
            }
        }

        // 4. Fixed Promo check (fixes legacy VIEW_DISKON_* missing DARI_JAM check!)
        decimal diskonPersen = 0;
        decimal diskonNominal = 0;
        string? kodeBarangBonus = null;
        string? namaBarangBonus = null;
        decimal bonusHarga = 0m;

        if (aktifPromo)
        {
            var promoItem = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                SELECT FIRST 1
                    bdi.JENIS_DISKON, bdi.POTONGAN_PERSEN, bdi.POTONGAN_RP, bdi.HARGA_SATUAN
                FROM BARANG_DISKON_PROMO bd
                JOIN BARANG_DISKON_PROMO_ITEM bdi ON bdi.KODE_PROMO = bd.KODE_PROMO
                WHERE TRIM(bdi.KODE_BARANG) = @Kode
                  AND COALESCE(bd.STATUS, 1) = 1
                  AND (
                    (bd.JENIS_PERIODE = 'Per Tanggal' AND CURRENT_DATE BETWEEN bd.DARI_TGL AND bd.SAMPAI_TGL)
                    OR (bd.JENIS_PERIODE = 'Per Jam' AND CURRENT_TIME BETWEEN bd.DARI_JAM AND bd.SAMPAI_JAM)
                    OR (bd.JENIS_PERIODE NOT IN ('Per Tanggal', 'Per Jam')
                        AND CURRENT_DATE BETWEEN bd.DARI_TGL AND bd.SAMPAI_TGL
                        AND CURRENT_TIME BETWEEN bd.DARI_JAM AND bd.SAMPAI_JAM)
                  )
                """, new { Kode = kodeBarang });

            if (promoItem is not null)
            {
                string jns = Convert.ToString(promoItem.JENIS_DISKON) ?? "";
                if (jns.Equals("PERSENTASE", StringComparison.OrdinalIgnoreCase))
                {
                    decimal.TryParse(Convert.ToString(promoItem.POTONGAN_PERSEN), out diskonPersen);
                    diskonNominal = Math.Round((harga * qty) * (diskonPersen / 100m), 2);
                }
                else if (promoItem.POTONGAN_RP is not null && Convert.ToDecimal(promoItem.POTONGAN_RP) > 0)
                {
                    diskonNominal = Convert.ToDecimal(promoItem.POTONGAN_RP) * qty;
                }
                else if (promoItem.HARGA_SATUAN is not null && Convert.ToDecimal(promoItem.HARGA_SATUAN) > 0)
                {
                    harga = Convert.ToDecimal(promoItem.HARGA_SATUAN);
                }
                sumber = "Promo";
            }

            // 5. Quantity discount check (BARANG_DISKON_JUMLAH) with fixed time check
            var qtyPromos = await conn.QueryAsync<dynamic>("""
                SELECT OPERATOR, JUMLAH, JENIS_DISKON, POTONGAN_PERSEN, POTONGAN_RP, HARGA_SATUAN
                FROM BARANG_DISKON_JUMLAH
                WHERE TRIM(KODE_BARANG) = @Kode
                  AND COALESCE(STATUS, 1) = 1
                  AND (
                    (JENIS_PERIODE = 'Per Tanggal' AND CURRENT_DATE BETWEEN DARI_TGL AND SAMPAI_TGL)
                    OR (JENIS_PERIODE = 'Per Jam' AND CURRENT_TIME BETWEEN DARI_JAM AND SAMPAI_JAM)
                    OR (JENIS_PERIODE NOT IN ('Per Tanggal', 'Per Jam')
                        AND CURRENT_DATE BETWEEN DARI_TGL AND SAMPAI_TGL
                        AND CURRENT_TIME BETWEEN DARI_JAM AND SAMPAI_JAM)
                  )
                """, new { Kode = kodeBarang });

            foreach (var qp in qtyPromos)
            {
                decimal threshold = Convert.ToDecimal(qp.JUMLAH);
                string op = (Convert.ToString(qp.OPERATOR) ?? ">=").Trim();
                bool match = op switch
                {
                    ">=" => qty >= threshold,
                    ">" => qty > threshold,
                    "=" => qty == threshold,
                    _ => qty >= threshold
                };
                if (!match) continue;

                if (qp.HARGA_SATUAN is not null && Convert.ToDecimal(qp.HARGA_SATUAN) > 0)
                    harga = Convert.ToDecimal(qp.HARGA_SATUAN);
                else if (qp.POTONGAN_RP is not null && Convert.ToDecimal(qp.POTONGAN_RP) > 0)
                    diskonNominal = Convert.ToDecimal(qp.POTONGAN_RP) * qty;
                else if (decimal.TryParse(Convert.ToString(qp.POTONGAN_PERSEN), out decimal p) && p > 0)
                {
                    diskonPersen = p;
                    diskonNominal = Math.Round((harga * qty) * (p / 100m), 2);
                }
                sumber = "DiskonJumlah";
                break;
            }

            // 6. Bonus Item Promo check (BARANG_BONUS / VIEW_DISKON_BARANG_BONUS)
            var bonusPromos = await conn.QueryAsync<dynamic>("""
                SELECT bb.OPERATOR, bb.JUMLAH, TRIM(bb.KODE_BARANG_BONUS) AS KODE_BARANG_BONUS,
                       COALESCE(bb.HARGA_SATUAN, 0) AS HARGA_SATUAN,
                       TRIM(COALESCE(b2.NAMA_BARANG, bb.KODE_BARANG_BONUS)) AS NAMA_BARANG_BONUS
                FROM BARANG_BONUS bb
                LEFT JOIN BARANG b2 ON TRIM(b2.KODE_BARANG) = TRIM(bb.KODE_BARANG_BONUS)
                WHERE TRIM(bb.KODE_BARANG) = @Kode
                  AND COALESCE(bb.STATUS, 1) = 1
                  AND (
                    (bb.JENIS_PERIODE = 'Per Tanggal' AND CURRENT_DATE BETWEEN bb.DARI_TGL AND bb.SAMPAI_TGL)
                    OR (bb.JENIS_PERIODE = 'Per Jam' AND CURRENT_TIME BETWEEN bb.DARI_JAM AND bb.SAMPAI_JAM)
                    OR (bb.JENIS_PERIODE NOT IN ('Per Tanggal', 'Per Jam')
                        AND CURRENT_DATE BETWEEN bb.DARI_TGL AND bb.SAMPAI_TGL
                        AND CURRENT_TIME BETWEEN bb.DARI_JAM AND bb.SAMPAI_JAM)
                  )
                """, new { Kode = kodeBarang });

            foreach (var bp in bonusPromos)
            {
                decimal threshold = Convert.ToDecimal(bp.JUMLAH ?? 0m);
                string op = (Convert.ToString(bp.OPERATOR) ?? ">=").Trim();
                bool match = op switch
                {
                    ">=" => qty >= threshold,
                    ">" => qty > threshold,
                    "=" => qty == threshold,
                    _ => qty >= threshold
                };
                if (!match) continue;
                kodeBarangBonus = Convert.ToString(bp.KODE_BARANG_BONUS)?.Trim();
                namaBarangBonus = Convert.ToString(bp.NAMA_BARANG_BONUS)?.Trim();
                bonusHarga = Convert.ToDecimal(bp.HARGA_SATUAN ?? 0m);
                break;
            }
        }

        return new ItemPriceQuote
        {
            KodeBarang = kodeBarang,
            NamaBarang = item.NAMA_BARANG,
            SatuanDasar = satuanDasar,
            Satuan = effectiveSatuan,
            JmlKonversi = jmlKonversi,
            Qty = qty,
            HargaBeli = Convert.ToDecimal(item.HRG_BELI),
            HargaSatuan = harga,
            DiskonPersen = diskonPersen,
            DiskonNominal = diskonNominal,
            Subtotal = Math.Max(0, (harga * qty) - diskonNominal),
            StokAkhir = Convert.ToDecimal(item.STOK_AKHIR),
            PoinItem = Convert.ToInt32(item.POIN),
            StPoinItem = Convert.ToInt32(item.STPOIN),
            DptVoucher = Convert.ToInt32(item.DPT_VOUCHER ?? 1),
            SumberHarga = sumber,
            KodeBarangBonus = kodeBarangBonus,
            NamaBarangBonus = namaBarangBonus,
            BonusHarga = bonusHarga,
            WholesaleTiers = tampilHrgGrosir ? wholesaleTiers : []
        };
    }

    public async Task<CartTotalPromoResult?> EvaluateCartTotalPromoAsync(decimal cartTotal)
    {
        if (cartTotal <= 0m) return null;
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var aktifPromo = await conn.ExecuteScalarAsync<int?>("SELECT FIRST 1 COALESCE(AKTIF_PROMO, 1) FROM SETING") ?? 1;
        if (aktifPromo != 1) return null;

        var rows = await conn.QueryAsync<dynamic>("""
            SELECT TRIM(bdt.KODE_PROMO) AS KODE_PROMO,
                   TRIM(COALESCE(bdt.OPERATOR, '>=')) AS OPERATOR,
                   COALESCE(bdt.NOMINAL, 0) AS NOMINAL,
                   COALESCE(bdti.POTONGAN_PERSEN, '0') AS POTONGAN_PERSEN,
                   TRIM(COALESCE(bdti.KODE_BARANG_BONUS, '')) AS KODE_BARANG,
                   TRIM(COALESCE(b.NAMA_BARANG, '')) AS NAMA_BARANG
            FROM BARANG_DISKON_TOTAL bdt
            LEFT JOIN BARANG_DISKON_TOTAL_ITEM bdti ON bdti.KODE_PROMO = bdt.KODE_PROMO
            LEFT JOIN BARANG b ON TRIM(b.KODE_BARANG) = TRIM(bdti.KODE_BARANG_BONUS)
            WHERE COALESCE(bdt.STATUS, 1) = 1
              AND (
                (bdt.JENIS_PERIODE = 'Per Tanggal' AND CURRENT_DATE BETWEEN bdt.DARI_TGL AND bdt.SAMPAI_TGL)
                OR (bdt.JENIS_PERIODE = 'Per Jam' AND CURRENT_TIME BETWEEN bdt.DARI_JAM AND bdt.SAMPAI_JAM)
                OR (bdt.JENIS_PERIODE NOT IN ('Per Tanggal', 'Per Jam')
                    AND CURRENT_DATE BETWEEN bdt.DARI_TGL AND bdt.SAMPAI_TGL
                    AND CURRENT_TIME BETWEEN bdt.DARI_JAM AND bdt.SAMPAI_JAM)
              )
            ORDER BY bdt.NOMINAL DESC
            """);

        foreach (var r in rows)
        {
            decimal minNom = Convert.ToDecimal(r.NOMINAL ?? 0m);
            string op = Convert.ToString(r.OPERATOR)?.Trim() ?? ">=";
            bool match = op switch
            {
                ">=" => cartTotal >= minNom,
                ">" => cartTotal > minNom,
                "=" => cartTotal == minNom,
                _ => cartTotal >= minNom
            };
            if (!match) continue;

            decimal.TryParse(Convert.ToString(r.POTONGAN_PERSEN), out decimal pct);
            string? kb = Convert.ToString(r.KODE_BARANG)?.Trim();
            string? nb = Convert.ToString(r.NAMA_BARANG)?.Trim();
            return new CartTotalPromoResult
            {
                KodePromo = Convert.ToString(r.KODE_PROMO)?.Trim() ?? string.Empty,
                Operator = op,
                NominalMinimal = minNom,
                PotonganPersen = pct,
                KodeBarangBonus = string.IsNullOrEmpty(kb) ? null : kb,
                NamaBarangBonus = string.IsNullOrEmpty(nb) ? null : nb
            };
        }

        return null;
    }

    /// <summary>
    /// Mem-parse barcode timbangan retail EAN-13 (13 digit, prefix "20" atau "21": 2 digit prefix + 5 digit PLU + 5 digit berat gram + 1 check digit).
    /// </summary>
    public static bool TryParseScaleBarcode(string code, out string plu5, out string pluTrimmed, out decimal weightKg)
    {
        plu5 = string.Empty;
        pluTrimmed = string.Empty;
        weightKg = 0m;

        var s = (code ?? string.Empty).Trim();
        if (s.Length != 13 || (!s.StartsWith("20") && !s.StartsWith("21")))
            return false;
        for (int i = 0; i < 13; i++)
        {
            if (s[i] < '0' || s[i] > '9') return false;
        }

        plu5 = s.Substring(2, 5);
        pluTrimmed = plu5.TrimStart('0');
        if (string.IsNullOrEmpty(pluTrimmed)) pluTrimmed = "0";
        if (int.TryParse(s.Substring(7, 5), out int grams) && grams > 0)
            weightKg = Math.Round(grams / 1000m, 3);

        return true;
    }
}

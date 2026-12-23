using Dapper;
using KasirApiService.Core.Data;

namespace KasirApiService.Core.Services;

public sealed class ItemPriceQuote
{
    public string KodeBarang { get; set; } = string.Empty;
    public string NamaBarang { get; set; } = string.Empty;
    public string Satuan { get; set; } = string.Empty;
    public decimal Qty { get; set; }
    public decimal HargaBeli { get; set; }
    public decimal HargaSatuan { get; set; }
    public decimal DiskonPersen { get; set; }
    public decimal DiskonNominal { get; set; }
    public decimal Subtotal { get; set; }
    public string SumberHarga { get; set; } = "Normal";
    public string? KodeBarangBonus { get; set; }
}

public sealed class PricingPromoService
{
    private readonly IFirebirdDbFactory _db;

    public PricingPromoService(IFirebirdDbFactory db) => _db = db;

    public async Task<ItemPriceQuote?> QuoteItemAsync(string kodeOrBarcode, decimal qty = 1, string? kodePelanggan = null, string? satuanJual = null)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var item = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                TRIM(KODE_BARANG) AS KODE_BARANG,
                TRIM(NAMA_BARANG) AS NAMA_BARANG,
                TRIM(SATUAN) AS SATUAN,
                COALESCE(HRG_BELI, 0) AS HRG_BELI,
                COALESCE(HRG_JUAL, 0) AS HRG_JUAL,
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
            """, new { Key = kodeOrBarcode.Trim() });

        if (item is null) return null;

        string kodeBarang = item.KODE_BARANG;
        decimal harga = Convert.ToDecimal(item.HRG_JUAL);
        string sumber = "Normal";

        // 1. Multi-satuan conversion check
        if (!string.IsNullOrWhiteSpace(satuanJual))
        {
            var conv = await conn.QueryFirstOrDefaultAsync<dynamic>("""
                SELECT FIRST 1 JML_KONVERSI, HRG_PERSATUAN
                FROM KONVERSI_SATUAN
                WHERE TRIM(KODE_BARANG) = @Kode AND UPPER(TRIM(KODE_SATUAN)) = UPPER(@Sat)
                """, new { Kode = kodeBarang, Sat = satuanJual.Trim() });
            if (conv is not null && conv.HRG_PERSATUAN is not null && Convert.ToDecimal(conv.HRG_PERSATUAN) > 0)
            {
                harga = Convert.ToDecimal(conv.HRG_PERSATUAN);
                sumber = $"Satuan:{satuanJual.Trim()}";
            }
        }

        // 2. Customer level price (if member has PLEVEL "Level 1".."Level 5" or "1".."5")
        if (!string.IsNullOrWhiteSpace(kodePelanggan) && !string.Equals(kodePelanggan, "Tunai", StringComparison.OrdinalIgnoreCase))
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
                if (lvlPrice > 0)
                {
                    harga = lvlPrice;
                    sumber = $"LevelMember:{plevel}";
                }
            }
        }

        // 3. Tiered wholesale price (HRGTINGKAT1..5)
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
            if (price > 0 && qty >= min && (max <= 0 || qty <= max))
            {
                harga = price;
                sumber = $"GrosirTingkat:{idx}";
                break;
            }
        }

        // 4. Fixed Promo check (fixes legacy VIEW_DISKON_* missing DARI_JAM check!)
        decimal diskonPersen = 0;
        decimal diskonNominal = 0;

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

        return new ItemPriceQuote
        {
            KodeBarang = kodeBarang,
            NamaBarang = item.NAMA_BARANG,
            Satuan = string.IsNullOrWhiteSpace(satuanJual) ? item.SATUAN : satuanJual.Trim(),
            Qty = qty,
            HargaBeli = Convert.ToDecimal(item.HRG_BELI),
            HargaSatuan = harga,
            DiskonPersen = diskonPersen,
            DiskonNominal = diskonNominal,
            Subtotal = Math.Max(0, (harga * qty) - diskonNominal),
            SumberHarga = sumber
        };
    }
}

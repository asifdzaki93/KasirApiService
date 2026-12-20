namespace KasirApiService.Core.Models;

public sealed record BulkItemStatusRequest(
    List<string> Codes,
    bool Aktif);

public sealed record BulkItemAttributesRequest(
    List<string> Codes,
    string? Divisi = null,
    string? Kelompok = null,
    string? KodeRak = null,
    string? Pemasok = null,
    string? Satuan = null,
    string? Jenis = null,
    int? Konsinyasi = null,
    int? CekFisik = null,
    int? StPoin = null,
    int? DptVoucher = null);

public sealed record BulkPricingPreviewItem(
    string KodeBarang,
    string NamaBarang,
    decimal HrgBeli,
    decimal OldHrgJual,
    decimal NewHrgJual,
    decimal DeltaRp,
    decimal OldMargin,
    decimal NewMargin,
    bool IsBelowCost);

public sealed record BulkItemPricingRequest(
    List<string> Codes,
    string Mode, // pct_jual | rp_jual | pct_beli | set_margin
    decimal Value,
    int RoundingStep = 0, // 0 | 100 | 500 | 1000
    bool PreviewOnly = true);

public sealed record BulkDeleteRequest(
    List<string> Codes);

public sealed record BulkOperationResult(
    int Affected,
    int Deleted = 0,
    int Deactivated = 0,
    int Skipped = 0,
    List<string>? Errors = null,
    List<BulkPricingPreviewItem>? Preview = null);

public sealed record BarcodePdfItem(
    string KodeBarang,
    int Copies = 1);

public sealed record BarcodePdfRequest(
    List<BarcodePdfItem> Items,
    string PaperMode = "a4", // a4 | roll
    string Preset = "a4_3x8", // a4_3x8 | a4_3x7 | a4_4x10 | roll_1c_50x30 | roll_1c_58x40 | roll_1c_40x30 | roll_2c_40x30 | roll_2c_35x22 | roll_3c_33x15 | custom
    string Template = "pricetag_normal", // pricetag_normal | pricetag_compact | pricetag_promo | barcode_label | pricetag (alias)
    float LabelWidthMm = 70f,
    float LabelHeightMm = 37f,
    int Columns = 3,
    float HorizontalGapMm = 0f,
    float VerticalGapMm = 0f,
    float PageMarginLeftMm = 0f,
    float PageMarginTopMm = 0f,
    string? StoreName = null,
    bool ShowStoreName = true,
    bool ShowName = true,
    bool ShowPrice = true,
    bool ShowUnit = true,
    bool ShowPlu = true,
    bool ShowRackCode = true,
    bool ShowWholesalePrice = false,
    string CodeSource = "barcode", // barcode | plu
    string LabelTopInfo = "nama"); // nama | alias | barcode2 | none (paritas Brcd_Info di Setting.ini)

public sealed record ItemsExportPdfRequest(
    List<string> Codes,
    string? Title = null);

public sealed record LabelRenderItem(
    string KodeBarang,
    string Barcode,
    string Barcode2,
    string NamaBarang,
    string Alias,
    string Satuan,
    string KodeRak,
    decimal HrgJual,
    decimal HrgTingkat1,
    int Htingkat1Min,
    int Htingkat1Max,
    decimal HrgKonversi,
    string SatuanKonversi,
    string NamaKelompok = "");


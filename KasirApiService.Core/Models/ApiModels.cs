namespace KasirApiService.Core.Models;

public sealed record ApiResponse<T>(
    bool Success,
    T? Data,
    object? Meta = null,
    string? Error = null)
{
    public static ApiResponse<T> Ok(T data, object? meta = null) => new(true, data, meta, null);
    public static ApiResponse<T> Fail(string error) => new(false, default, null, error);
}

public sealed record PagedMeta(
    int Total,
    int Page,
    int Limit,
    int TotalPages,
    bool HasMore)
{
    public static PagedMeta Create(int total, int page, int limit)
    {
        int totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)limit));
        return new PagedMeta(total, page, limit, totalPages, page * limit < total);
    }
}

public sealed class LoginRequest
{
    public string UsrId { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public sealed class SetApiPasswordRequest
{
    public string NewPassword { get; set; } = string.Empty;
}

public sealed class UpsertItemRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public string? KodeCari { get; set; }
    public string? NamaBarang { get; set; }
    public string? Alias { get; set; }
    public string? Barcode { get; set; }
    public string? Barcode2 { get; set; }
    public string? Satuan { get; set; }
    public string? Divisi { get; set; }
    public string? Kelompok { get; set; }
    public string? Pemasok { get; set; }
    public string? KodeRak { get; set; }
    public string? Jenis { get; set; } = "Barang";
    public string? ThnProduksi { get; set; }
    public decimal JmlReorder { get; set; }
    public decimal HrgBeli { get; set; }
    public decimal? Margin { get; set; }
    public decimal HrgJual { get; set; }
    public decimal? Hpp { get; set; }
    public decimal StokMin { get; set; }
    public decimal StokMaks { get; set; }
    public string? Exp { get; set; }
    public string? Keterangan { get; set; }
    public int CekFisik { get; set; }
    public int DptVoucher { get; set; } = 1;
    public int StPoin { get; set; }
    public int Poin { get; set; }
    public int PoinPenukaran { get; set; }
    public int Komisi { get; set; }
    public int Konsinyasi { get; set; }
    public int Aktif { get; set; } = 1;
    public ItemPricingRequest? Pricing { get; set; }
    public List<UnitConversionRequest>? Units { get; set; }
    public List<BundleComponentRequest>? BundleComponents { get; set; }
}

public sealed class ItemPricingRequest
{
    public decimal Margin1 { get; set; }
    public decimal Margin2 { get; set; }
    public decimal Margin3 { get; set; }
    public decimal Margin4 { get; set; }
    public decimal Margin5 { get; set; }
    public decimal LevelHrg1 { get; set; }
    public decimal LevelHrg2 { get; set; }
    public decimal LevelHrg3 { get; set; }
    public decimal LevelHrg4 { get; set; }
    public decimal LevelHrg5 { get; set; }
    public decimal HrgTingkat1Min { get; set; }
    public decimal HrgTingkat1Max { get; set; }
    public decimal HrgTingkat1 { get; set; }
    public decimal HrgTingkat2Min { get; set; }
    public decimal HrgTingkat2Max { get; set; }
    public decimal HrgTingkat2 { get; set; }
    public decimal HrgTingkat3Min { get; set; }
    public decimal HrgTingkat3Max { get; set; }
    public decimal HrgTingkat3 { get; set; }
    public decimal HrgTingkat4Min { get; set; }
    public decimal HrgTingkat4Max { get; set; }
    public decimal HrgTingkat4 { get; set; }
    public decimal HrgTingkat5Min { get; set; }
    public decimal HrgTingkat5Max { get; set; }
    public decimal HrgTingkat5 { get; set; }
}

public sealed record NextPluResponse(
    string KodeBarang,
    string KodeCari,
    string Barcode,
    string Divisi,
    string Kelompok);

public sealed record ItemsSummaryResponse(
    int TotalSku,
    int TotalAktif,
    int LowStockCount,
    int ZeroStockCount,
    int KonsinyasiCount,
    decimal TotalAssetHpp,
    decimal TotalAssetBeli,
    decimal TotalAssetPositiveHpp);

public sealed class DashboardSummaryDto
{
    public decimal TotalOmzet { get; set; }
    public decimal TotalHpp { get; set; }
    public decimal TotalLaba { get; set; }
    public int TotalTransaksi { get; set; }
    public int TransaksiLunas { get; set; }
    public decimal TotalNilaiStok { get; set; }
    public int StokMenipis { get; set; }
    public int PoAktifCount { get; set; }
    public decimal PoAktifTotal { get; set; }

    // Kompatibilitas field lama (BackOffice)
    public string Tanggal { get; set; } = string.Empty;
    public int TotalTransaksiHariIni { get; set; }
    public decimal OmzetHariIni { get; set; }
    public decimal LabaKotorHariIni { get; set; }
    public int TotalBarangAktif { get; set; }
    public int BarangStokMinimum { get; set; }
    public decimal TotalPiutang { get; set; }
    public decimal TotalHutang { get; set; }
}

public sealed class TrendItemDto
{
    public string Periode { get; set; } = string.Empty;
    public decimal Omzet { get; set; }
    public decimal Hpp { get; set; }
    public decimal Laba { get; set; }
    public int JmlTrans { get; set; }

    // Kompatibilitas field lama
    public int JmlJual { get; set; }
    public decimal LabaKotor { get; set; }
    public int JmlBeli { get; set; }
    public decimal TotalBeli { get; set; }
}

public sealed class TrendResponseDto
{
    public List<TrendItemDto> Items { get; set; } = [];
}

public sealed class SalesByGroupItemDto
{
    public string KodeKelompok { get; set; } = string.Empty;
    public string NamaKelompok { get; set; } = string.Empty;
    public decimal Omzet { get; set; }
    public decimal Hpp { get; set; }
    public decimal Laba { get; set; }
    public decimal Qty { get; set; }
}

public sealed class SalesByGroupResponseDto
{
    public decimal TotalOmzet { get; set; }
    public List<SalesByGroupItemDto> Items { get; set; } = [];
}

public sealed record LookupRefDto(
    string Kode,
    string Nama,
    string? ParentKode = null);

public sealed record MasterEnumsResponse(
    List<string> PaymentMethods,
    List<string> PurchaseTerms,
    List<string> MemberLevels,
    List<string> ItemTypes,
    List<string> Positions,
    List<string> Shifts,
    List<string> CashTypes,
    List<string> PettyCashGroups,
    List<string> CashGroups,
    List<string> UserLevels);

public sealed record SyncVersionsResponse(
    DateTime ServerTimeUtc,
    string Items,
    string Lookups,
    string Enums,
    string Customers,
    string Suppliers,
    string Employees,
    string Sales,
    string Purchasing,
    string Cash);

public sealed record LastPurchasePriceDto(
    string KodeBarang,
    decimal LastPurchasePrice,
    string? LastPurchaseDate,
    string? LastNotrans,
    string? KodePemasok,
    string? NamaPemasok,
    decimal MasterHrgBeli);

public sealed record MasterLookupsResponse(
    List<LookupRefDto> Divisions,
    List<LookupRefDto> Groups,
    List<LookupRefDto> Units,
    List<LookupRefDto> Racks,
    List<LookupRefDto> Suppliers,
    int BarcodeSameAsCode,
    DateTime CatalogTimestampUtc,
    MasterEnumsResponse? Enums = null);

public sealed record PriceLevelDto(int Level, decimal DiscountPercent, decimal Price);
public sealed record PriceTierDto(int Tier, int MinQty, int MaxQty, decimal Price);
public sealed record UnitConversionDto(string KodeSatuan, int JmlKonversi, decimal HrgPersatuan, string SBarcode);

public sealed record ScannedItemResponse(
    string KodeBarang,
    string NamaBarang,
    string MatchedCode,
    string MatchSource,
    string SatuanDasar,
    string SatuanJual,
    int JmlKonversi,
    decimal HrgBeli,
    decimal HrgJualDasar,
    decimal HrgJualSatuan,
    decimal StokAkhir,
    int Aktif,
    string? Gambar,
    List<PriceLevelDto> Levels,
    List<PriceTierDto> Tiers,
    List<UnitConversionDto> Units,
    int Konsinyasi = 0,
    string Pemasok = "",
    string Barcode = "");

public sealed class UnitConversionRequest
{
    public string KodeSatuan { get; set; } = string.Empty;
    public int JmlKonversi { get; set; } = 1;
    public decimal HrgPersatuan { get; set; }
    public string? SBarcode { get; set; }
}

public sealed class BundleComponentRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal Jml { get; set; } = 1;
}

public sealed class SaleItemRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal Qty { get; set; }
    public string? SatuanJual { get; set; }
    public decimal? HargaJualOverride { get; set; }
    public decimal DiskonPersen { get; set; }
    public decimal DiskonNominal { get; set; }
}

public sealed class CreateSaleRequest
{
    public string? KodePelanggan { get; set; } = "Tunai";
    public string? NamaPelanggan { get; set; } = "Tunai";
    public string CaraBayar { get; set; } = "Tunai";
    public string? KodeGudang { get; set; }
    public decimal Potongan { get; set; }
    public decimal DiskonPersen { get; set; }
    public decimal BiayaLain { get; set; }
    public decimal Dibayar { get; set; }
    public string? KodeVoucher { get; set; }
    public List<string>? KodeVouchers { get; set; }
    public decimal NilaiVoucher { get; set; }
    public string? JenisKartu { get; set; }
    public string? KodeBank { get; set; }
    public string? NoRefBank { get; set; }
    public decimal NilaiKartu { get; set; }
    public decimal AdminKartuPersen { get; set; }
    public decimal AdminKartuNilai { get; set; }
    public int PoinTukar { get; set; }
    public decimal NilaiPoin { get; set; }
    public int JmlCicilan { get; set; }
    public string? JenisCicilan { get; set; }
    public decimal BiayaAdminPersen { get; set; }
    public decimal BiayaAdmin { get; set; }
    public DateTime? TglJatuhTempo { get; set; }
    public string? PendingNotrans { get; set; }
    public string? KodeSetoran { get; set; }
    public string? NoRek { get; set; }
    public string? NamaRek { get; set; }
    public bool BlockBelowCost { get; set; }
    public bool AllowBelowCostOverride { get; set; }
    public string? SupervisorOverrideToken { get; set; }
    public bool AllowExceedCreditLimit { get; set; } = false;
    public List<SaleItemRequest> Items { get; set; } = [];
}

public sealed class PosAuditEventRequest
{
    public string Target { get; set; } = string.Empty;
    public string Keterangan { get; set; } = string.Empty;
    public string Aksi { get; set; } = "OVERRIDE";
    public string? SupervisorOverrideToken { get; set; }
}

public sealed class PendingSaleRequest
{
    public string? Notrans { get; set; }
    public string? KodePelanggan { get; set; } = "Tunai";
    public string? NamaPelanggan { get; set; } = "Tunai";
    public string CaraBayar { get; set; } = "Tunai";
    public List<SaleItemRequest> Items { get; set; } = [];
}

public sealed class SaleReturnRequest
{
    public string NoRefPenjualan { get; set; } = string.Empty;
    public string? KodeGudang { get; set; }
    public string? Keterangan { get; set; }
    public string? MetodeRefund { get; set; }
    public DateTime? TglRetur { get; set; }
    public List<SaleReturnItem> Items { get; set; } = [];
}

public sealed class SaleReturnItem
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal Qty { get; set; }
    public int? Urutan { get; set; }
    public string? SatuanJual { get; set; }
}

public sealed class InstallmentPayRequest
{
    public int SetoranKe { get; set; } = 1;
    public decimal JmlBayar { get; set; }
    public decimal Potongan { get; set; }
    public decimal Denda { get; set; }
    public string? CaraBayar { get; set; }
    public DateTime? TglBayar { get; set; }
    public string? KodeBank { get; set; }
    public string? NoRef { get; set; }
    public string? Keterangan { get; set; }
    public bool AutoPostToCashBook { get; set; } = true;
    public string? CashBookGroup { get; set; }
}

public sealed class BatchReceivablePayItem
{
    public string Notrans { get; set; } = string.Empty;
    public int SetoranKe { get; set; } = 1;
    public decimal JmlBayar { get; set; }
    public decimal Potongan { get; set; }
    public decimal Denda { get; set; }
    public string? CaraBayar { get; set; }
    public DateTime? TglBayar { get; set; }
    public string? KodeBank { get; set; }
    public string? NoRef { get; set; }
    public string? Keterangan { get; set; }
}

public sealed class BatchReceivablePayRequest
{
    public List<BatchReceivablePayItem> Items { get; set; } = [];
    public bool AutoPostToCashBook { get; set; } = true;
    public string? CashBookGroup { get; set; }
}

public sealed class PointOrGiftRedeemRequest
{
    public string KodePelanggan { get; set; } = string.Empty;
    public string? Keterangan { get; set; }
    public string? KodeGudang { get; set; }
    public List<PointOrGiftItem> Items { get; set; } = [];
}

public sealed class PointOrGiftItem
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal Jml { get; set; } = 1;
    public int PoinTukar { get; set; }
    public decimal Nilai { get; set; }
}

public sealed class ServiceOrderRequest
{
    public string KodeService { get; set; } = string.Empty;
    public string KodePelanggan { get; set; } = "Tunai";
    public string NamaPelanggan { get; set; } = "Tunai";
    public string? Keterangan { get; set; }
    public decimal Biaya { get; set; }
    public int Qty { get; set; } = 1;
    public decimal DiskonNilai { get; set; }
    public decimal UangMuka { get; set; }
    public int JmlCicilan { get; set; }
    public DateTime? TglSelesai { get; set; }
    public string Status { get; set; } = "Proses";
}

public sealed class ServiceOrderUpdateRequest
{
    public string Status { get; set; } = "Proses";
    public string? Keterangan { get; set; }
    public decimal? Biaya { get; set; }
    public DateTime? TglSelesai { get; set; }
    public DateTime? TglAmbil { get; set; }
}

public sealed class ServiceInstallmentPayRequest
{
    public int CicilanKe { get; set; } = 1;
    public decimal? JmlBayar { get; set; }
    public decimal Potongan { get; set; }
    public decimal Denda { get; set; }
    public string? Keterangan { get; set; }
}

public sealed class RedeemPointsToVoucherRequest
{
    public string KodePelanggan { get; set; } = string.Empty;
    public int PoinTukar { get; set; }
    public decimal NilaiVoucher { get; set; }
    public int MasaBerlakuHari { get; set; } = 30;
}

public sealed class InternalUsageRequest
{
    public string? KodeGudang { get; set; }
    public string? Keterangan { get; set; }
    public List<SaleReturnItem> Items { get; set; } = [];
}

public sealed class SetCustomerExpiredRequest
{
    public DateTime ExpiredDate { get; set; }
}

public sealed class AdjustCustomerPointsRequest
{
    public int NewPoin { get; set; }
    public string? Keterangan { get; set; }
}

public sealed class BarcodePrintRequest
{
    public List<BarcodePrintItem> Items { get; set; } = [];
}

public sealed class BarcodePrintItem
{
    public string KodeBarang { get; set; } = string.Empty;
    public int Copies { get; set; } = 1;
}

public sealed class CreatePurchaseRequest
{
    public string KodePemasok { get; set; } = string.Empty;
    public string? NoFaktur { get; set; }
    public string CaraBayar { get; set; } = "Tunai";
    public string? Keterangan { get; set; }
    public string? KodeGudang { get; set; }
    public decimal Potongan { get; set; }
    public decimal BiayaLain { get; set; }
    public decimal JmlBayar { get; set; }
    public int JmlCicilan { get; set; }
    public string? JenisCicilan { get; set; } = "Bulanan";
    public DateTime? TglJatuhTempo { get; set; }
    public string? KodeBank { get; set; }
    public string? NoRef { get; set; }
    public decimal BiayaAdminPersen { get; set; }
    public decimal BiayaAdmin { get; set; }
    public string? NoBg { get; set; }
    public decimal JmlBg { get; set; }
    public DateTime? TglBg { get; set; }
    public bool IsOrderOnly { get; set; }
    public List<PurchaseItemRequest> Items { get; set; } = [];
}

public sealed class PurchaseItemRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal Qty { get; set; }
    public decimal HargaBeli { get; set; }
    public decimal? HargaJual { get; set; }
    public decimal Diskon { get; set; }
    public DateTime? ExpDate { get; set; }
}

public sealed class ReceiveOrderRequest
{
    public string? KodeGudang { get; set; }
    public string? NoFaktur { get; set; }
    public string? CaraBayar { get; set; }
    public decimal? Potongan { get; set; }
    public decimal? BiayaLain { get; set; }
    public decimal? JmlBayar { get; set; }
    public int JmlCicilan { get; set; }
    public string? JenisCicilan { get; set; } = "Bulanan";
    public DateTime? TglJatuhTempo { get; set; }
    public string? KodeBank { get; set; }
    public string? NoRef { get; set; }
    public decimal BiayaAdminPersen { get; set; }
    public decimal BiayaAdmin { get; set; }
    public string? NoBg { get; set; }
    public decimal JmlBg { get; set; }
    public DateTime? TglBg { get; set; }
    public string? Catatan { get; set; }
    public List<PurchaseItemRequest>? Items { get; set; }
}

public sealed class PurchaseReturnRequest
{
    public string NoRefPembelian { get; set; } = string.Empty;
    public string? KodeGudang { get; set; }
    public string? Keterangan { get; set; }
    public string? MetodePenyelesaian { get; set; }
    public DateTime? TglRetur { get; set; }
    public List<SaleReturnItem> Items { get; set; } = [];
}

public sealed class StockAdjustmentRequest
{
    public string? KodeGudang { get; set; }
    public string? Keterangan { get; set; }
    public List<StockAdjustmentItem> Items { get; set; } = [];
}

public sealed class StockAdjustmentItem
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal StokFisik { get; set; }
}

public sealed class WarehouseMutationRequest
{
    public string GudangAsal { get; set; } = string.Empty;
    public string GudangTujuan { get; set; } = string.Empty;
    public List<SaleReturnItem> Items { get; set; } = [];
}

public sealed class BulkStockThresholdsRequest
{
    public List<string> KodeBarangs { get; set; } = [];
    public decimal? StokMin { get; set; }
    public decimal? StokMaks { get; set; }
    public decimal? JmlReorder { get; set; }
}

public sealed class BulkItemExpiryRequest
{
    public List<string> KodeBarangs { get; set; } = [];
    public DateTime? ExpDate { get; set; }
    public bool ClearExpiry { get; set; }
}

public sealed class BranchMutationRequest
{
    public string Jenis { get; set; } = "Mutasi Keluar";
    public string KodeGudang { get; set; } = "GD01";
    public string CabangAsal { get; set; } = string.Empty;
    public string CabangTujuan { get; set; } = string.Empty;
    public string? Catatan { get; set; }
    public string? KodeReferensi { get; set; }
    public List<SaleReturnItem> Items { get; set; } = [];
}

public sealed class PettyCashRequest
{
    public string Kelompok { get; set; } = "Kantor";
    public string Jenis { get; set; } = "Masuk";
    public string Keterangan { get; set; } = string.Empty;
    public decimal Nominal { get; set; }
    public DateTime? Tgl { get; set; }
    public string? NoInvoice { get; set; }
    public string? JenisBiaya { get; set; }
    public string? JenisNeraca { get; set; }
    public string? KodePemasok { get; set; }
}

public sealed class PettyCashUpdateRequest
{
    public string Kelompok { get; set; } = "Kantor";
    public string Jenis { get; set; } = "Masuk";
    public string Keterangan { get; set; } = string.Empty;
    public decimal Nominal { get; set; }
    public DateTime? Tgl { get; set; }
    public string? NoInvoice { get; set; }
    public string? JenisBiaya { get; set; }
    public string? JenisNeraca { get; set; }
    public string? KodePemasok { get; set; }
    public string Alasan { get; set; } = string.Empty;
}

public sealed class PettyCashDeleteRequest
{
    public string Alasan { get; set; } = string.Empty;
}

public sealed class CashTransferRequest
{
    public string FromKelompok { get; set; } = "Kantor";
    public string ToKelompok { get; set; } = "Bank";
    public decimal Nominal { get; set; }
    public string? Keterangan { get; set; }
    public DateTime? Tgl { get; set; }
}

public sealed class GiroClearRequest
{
    public DateTime? TglCair { get; set; }
    public bool AutoPostToCashBook { get; set; } = true;
    public string CashBookGroup { get; set; } = "Bank";
    public string? Catatan { get; set; }
}

public sealed class OpenShiftRequest
{
    public decimal SaldoAwal { get; set; }
    public string? Keterangan { get; set; }
}

public sealed class SetoranKasirRequest
{
    public string? Notrans { get; set; }
    public decimal SaldoAwal { get; set; }
    public decimal JmlSetor { get; set; }
    public decimal JmlTransTunai { get; set; }
    public string? Catatan { get; set; }
    public List<SetoranDenomItem> Denominations { get; set; } = [];
}

public sealed class SetoranDenomItem
{
    public string Jenis { get; set; } = "Tunai";
    public decimal Nominal { get; set; }
    public int Jml { get; set; }
    public string? Keterangan { get; set; }
}

public sealed class SettleDepositBankRequest
{
    public decimal? TotalBruto { get; set; }
    public decimal? TotalAdminDitagih { get; set; }
    public decimal MdrBank { get; set; }
    public DateTime? TglSettlement { get; set; }
    public string? BankGroup { get; set; } = "Bank";
    public string? Catatan { get; set; }
}

public sealed class UserCreateUpdateRequest
{
    public string KodeKaryawan { get; set; } = string.Empty;
    public string UsrId { get; set; } = string.Empty;
    public string NamaKaryawan { get; set; } = string.Empty;
    public string UsrLevel { get; set; } = "Kasir";
    public int Aktif { get; set; } = 1;
    public string? ApiPassword { get; set; }
}

public sealed class UserMenuPermissionItem
{
    public string IdMenu { get; set; } = string.Empty;
    public int Tampil { get; set; }
}

public sealed class VoucherRequest
{
    public string KodeVoucher { get; set; } = string.Empty;
    public decimal Nilai { get; set; }
    public DateTime TglMulai { get; set; }
    public DateTime TglAkhir { get; set; }
    public int Jml { get; set; } = 1;
    public int Status { get; set; } = 1;
}

public sealed class PromoQtyRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public string Operator { get; set; } = ">=";
    public decimal Jumlah { get; set; }
    public string JenisDiskon { get; set; } = "PERSENTASE";
    public decimal PotonganRp { get; set; }
    public string PotonganPersen { get; set; } = "0";
    public decimal HargaSatuan { get; set; }
    public string JenisPeriode { get; set; } = "Per Tanggal";
    public DateTime DariTgl { get; set; }
    public DateTime SampaiTgl { get; set; }
    public string DariJam { get; set; } = "00:00:00";
    public string SampaiJam { get; set; } = "23:59:59";
    public int Status { get; set; } = 1;
}

public sealed class GiroRequest
{
    public string NoBg { get; set; } = string.Empty;
    public decimal JmlBg { get; set; }
    public DateTime JatuhTempo { get; set; }
    public string? NoRef { get; set; }
    public string? Keterangan { get; set; }
}

public sealed record ReportChartPointDto(
    string Label,
    decimal BarValue,
    decimal LineValue);

public sealed record ReportBreakdownDto(
    string Name,
    string Subtitle,
    decimal Amount,
    string AmountText,
    string PercentText,
    double ProgressPercent);

public sealed record ReportPieSliceDto(
    string Key,
    string Label,
    decimal Value,
    string ValueText,
    string PercentText,
    double Percent,
    bool IsOther = false);

public sealed class ReportSummaryMeta
{
    public int Total { get; set; }
    public int Displayed { get; set; }
    public int Page { get; set; } = 1;
    public int Limit { get; set; } = 50;
    public int TotalPages { get; set; } = 1;
    public bool HasMore { get; set; }
    public string ReportTitle { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Kpi1Title { get; set; } = string.Empty;
    public string Kpi1Value { get; set; } = string.Empty;
    public string Kpi1Sub { get; set; } = string.Empty;
    public string Kpi2Title { get; set; } = string.Empty;
    public string Kpi2Value { get; set; } = string.Empty;
    public string Kpi2Sub { get; set; } = string.Empty;
    public string Kpi3Title { get; set; } = string.Empty;
    public string Kpi3Value { get; set; } = string.Empty;
    public string Kpi3Sub { get; set; } = string.Empty;
    public string Kpi4Title { get; set; } = string.Empty;
    public string Kpi4Value { get; set; } = string.Empty;
    public string Kpi4Sub { get; set; } = string.Empty;
    public double Kpi3Progress { get; set; }
    public bool ShowKpi3Progress { get; set; }
    public string ChartTitle { get; set; } = string.Empty;
    public string ChartSubtitle { get; set; } = string.Empty;
    public string PrimarySeriesLabel { get; set; } = "Omzet";
    public string SecondarySeriesLabel { get; set; } = "Laba";
    public bool ShowLineSeries { get; set; } = true;
    public bool IsCurrencyChart { get; set; } = true;
    public string BreakdownTitle { get; set; } = string.Empty;
    public string Footnote { get; set; } = string.Empty;
    public string CategoryPieTitle { get; set; } = string.Empty;
    public List<ReportChartPointDto> ChartPoints { get; set; } = [];
    public List<ReportBreakdownDto> Breakdowns { get; set; } = [];
    public List<ReportPieSliceDto> CategoryPie { get; set; } = [];

    public ReportSummaryMeta CreatePageMeta(int page, int limit, int displayed) => new()
    {
        Total = Total,
        Displayed = displayed,
        Page = page,
        Limit = limit,
        TotalPages = Math.Max(1, (int)Math.Ceiling(Total / (double)limit)),
        HasMore = (page * limit) < Total,
        ReportTitle = ReportTitle,
        Subtitle = Subtitle,
        Kpi1Title = Kpi1Title,
        Kpi1Value = Kpi1Value,
        Kpi1Sub = Kpi1Sub,
        Kpi2Title = Kpi2Title,
        Kpi2Value = Kpi2Value,
        Kpi2Sub = Kpi2Sub,
        Kpi3Title = Kpi3Title,
        Kpi3Value = Kpi3Value,
        Kpi3Sub = Kpi3Sub,
        Kpi4Title = Kpi4Title,
        Kpi4Value = Kpi4Value,
        Kpi4Sub = Kpi4Sub,
        Kpi3Progress = Kpi3Progress,
        ShowKpi3Progress = ShowKpi3Progress,
        ChartTitle = ChartTitle,
        ChartSubtitle = ChartSubtitle,
        PrimarySeriesLabel = PrimarySeriesLabel,
        SecondarySeriesLabel = SecondarySeriesLabel,
        ShowLineSeries = ShowLineSeries,
        IsCurrencyChart = IsCurrencyChart,
        BreakdownTitle = BreakdownTitle,
        Footnote = Footnote,
        CategoryPieTitle = CategoryPieTitle,
        ChartPoints = page == 1 ? ChartPoints : [],
        Breakdowns = page == 1 ? Breakdowns : [],
        CategoryPie = page == 1 ? CategoryPie : []
    };
}

public sealed record ReportDataset(
    List<Dictionary<string, object?>> Rows,
    ReportSummaryMeta Meta);

public sealed class PromoPeriodItemDto
{
    public string KodeBarang { get; set; } = string.Empty;
    public string JenisDiskon { get; set; } = "PERSENTASE";
    public decimal PotonganPersen { get; set; }
    public decimal PotonganRp { get; set; }
    public decimal HargaSatuan { get; set; }
}

public sealed class PromoPeriodRequest
{
    public string KodePromo { get; set; } = string.Empty;
    public string JenisPeriode { get; set; } = "Per Tanggal";
    public DateTime DariTgl { get; set; } = DateTime.Today;
    public DateTime SampaiTgl { get; set; } = DateTime.Today.AddMonths(1);
    public string DariJam { get; set; } = "00:00:00";
    public string SampaiJam { get; set; } = "23:59:59";
    public int Status { get; set; } = 1;
    public List<PromoPeriodItemDto> Items { get; set; } = [];
}

public sealed class PromoTotalRequest
{
    public string KodePromo { get; set; } = string.Empty;
    public string Operator { get; set; } = ">=";
    public decimal Nominal { get; set; }
    public string PotonganPersen { get; set; } = "0";
    public string? KodeBarangBonus { get; set; }
    public string JenisPeriode { get; set; } = "Per Tanggal";
    public DateTime DariTgl { get; set; } = DateTime.Today;
    public DateTime SampaiTgl { get; set; } = DateTime.Today.AddMonths(1);
    public string DariJam { get; set; } = "00:00:00";
    public string SampaiJam { get; set; } = "23:59:59";
    public int Status { get; set; } = 1;
}

public sealed class PromoBonusRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public string Operator { get; set; } = ">=";
    public decimal Jumlah { get; set; } = 1;
    public string KodeBarangBonus { get; set; } = string.Empty;
    public decimal HargaSatuan { get; set; }
    public string JenisPeriode { get; set; } = "Per Tanggal";
    public DateTime DariTgl { get; set; } = DateTime.Today;
    public DateTime SampaiTgl { get; set; } = DateTime.Today.AddMonths(1);
    public string DariJam { get; set; } = "00:00:00";
    public string SampaiJam { get; set; } = "23:59:59";
    public int Status { get; set; } = 1;
}

public sealed class GiroUpdateRequest
{
    public decimal? JmlBg { get; set; }
    public DateTime? JatuhTempo { get; set; }
    public string? NoRef { get; set; }
    public string? Keterangan { get; set; }
}

public sealed class ConsignmentSettleRequest
{
    public string KodePemasok { get; set; } = string.Empty;
    public decimal Nominal { get; set; }
    public string KelompokKas { get; set; } = "Kantor";
    public string? Keterangan { get; set; }
}

public sealed class ConsignmentReceiveItemRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal Qty { get; set; }
    public decimal HargaBeli { get; set; }
    public decimal? HargaJual { get; set; }
}

public sealed class ConsignmentReceiveRequest
{
    public string KodePemasok { get; set; } = string.Empty;
    public string? KodeGudang { get; set; }
    public string? Keterangan { get; set; }
    public bool UpdateHarga { get; set; } = true;
    public List<ConsignmentReceiveItemRequest> Items { get; set; } = new();
}

public sealed class ConsignmentReturnItemRequest
{
    public string KodeBarang { get; set; } = string.Empty;
    public decimal Qty { get; set; }
}

public sealed class ConsignmentReturnRequest
{
    public string KodePemasok { get; set; } = string.Empty;
    public string? KodeGudang { get; set; }
    public string? Keterangan { get; set; }
    public List<ConsignmentReturnItemRequest> Items { get; set; } = new();
}

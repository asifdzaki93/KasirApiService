namespace KasirApiService.Core.Models;

public sealed record SupplierListItemDto(
    long Pid,
    string KodePemasok,
    string NamaPemasok,
    string Alamat,
    string Kota,
    string NoTlp,
    string NoHp,
    string Email,
    DateTime? TglLahir,
    decimal BatasKredit,
    int Aktif,
    int SkuCount,
    int TotalPoCount,
    decimal SisaHutang,
    DateTime? TglBeliAkhir);

public sealed record SupplierSummaryDto(
    int Total,
    int Aktif,
    int Nonaktif,
    int WithDebt,
    decimal TotalHutang,
    decimal TotalCreditLimit,
    int DistinctCities,
    int TotalSkuSupplied,
    List<string> Cities);

public sealed record SupplierRecentTxDto(
    string NoTrans,
    DateTime? TglTrans,
    string CaraBayar,
    decimal JmlBayar,
    int StatusTerbayar);

public sealed record SupplierDetailDto(
    SupplierListItemDto Profile,
    List<SupplierRecentTxDto> RecentTransactions);

public sealed record UpsertSupplierRequest(
    string KodePemasok,
    string NamaPemasok,
    string? Alamat = null,
    string? Kota = null,
    string? NoTlp = null,
    string? NoHp = null,
    string? Email = null,
    DateTime? TglLahir = null,
    decimal BatasKredit = 0m,
    int Aktif = 1);

public sealed record CustomerListItemDto(
    int Pid,
    string KodePelanggan,
    string KodePelanggan2,
    string NamaPelanggan,
    string Alamat,
    string Kota,
    string NoTlp,
    string NoHp,
    string Email,
    DateTime? TglLahir,
    decimal BatasKredit,
    int Aktif,
    string JenisPelanggan,
    string Plevel,
    int Poin,
    DateTime? TglDaftar,
    DateTime? Expired,
    int StPoin,
    int StDiskon,
    bool HasGambar,
    int TotalTransCount,
    decimal TotalBelanja,
    decimal SisaPiutang,
    bool IsExpired,
    bool IsExpiringSoon);

public sealed record CustomerSummaryDto(
    int Total,
    int Aktif,
    int Nonaktif,
    int WithPoints,
    long TotalPoints,
    int ExpiringSoon,
    int Expired,
    int WithReceivable,
    decimal TotalPiutang,
    List<string> Cities,
    List<string> Levels);

public sealed record CustomerRecentTxDto(
    string NoTrans,
    DateTime? TglTrans,
    string CaraBayar,
    decimal TotalTrans,
    int StatusTerbayar);

public sealed record CustomerDetailDto(
    CustomerListItemDto Profile,
    List<CustomerRecentTxDto> RecentTransactions);

public sealed record UpsertCustomerRequest(
    string KodePelanggan,
    string NamaPelanggan,
    string? KodePelanggan2 = null,
    string? Alamat = null,
    string? Kota = null,
    string? NoTlp = null,
    string? NoHp = null,
    string? Email = null,
    DateTime? TglLahir = null,
    decimal BatasKredit = 0m,
    string? JenisPelanggan = null,
    string? Plevel = "Level 1",
    int? Poin = null,
    DateTime? TglDaftar = null,
    DateTime? Expired = null,
    int StPoin = 0,
    int StDiskon = 1,
    int Aktif = 1);

public sealed record PartnerBulkStatusRequest(
    List<string> Codes,
    bool Aktif);

public sealed record PartnerBulkDeleteRequest(
    List<string> Codes);

public sealed record CustomerBulkOptionsRequest(
    List<string> Codes,
    string? Plevel = null,
    int? StPoin = null,
    int? StDiskon = null);

public sealed record MemberCardPdfRequest(
    List<string> Codes,
    string? StoreName = null);

public sealed record PartnersExportPdfRequest(
    List<string> Codes,
    string? Title = null);

public sealed record NextCodeResponse(string NextCode);

public sealed record EmployeeListItemDto(
    string KodeKaryawan,
    string NamaKaryawan,
    string Alamat,
    string Kota,
    string Jabatan,
    string NoTlp,
    string NoHp,
    string Email,
    DateTime? TglLahir,
    int Aktif,
    string JnsKomisi,
    decimal Komisi,
    bool HasGambar);

public sealed record EmployeeSummaryDto(
    int Total,
    int Aktif,
    int Nonaktif,
    int WithCommission,
    List<string> Roles,
    List<string> Cities);

public sealed record UpsertEmployeeRequest(
    string KodeKaryawan,
    string NamaKaryawan,
    string? Alamat = null,
    string? Kota = null,
    string? Jabatan = "Kasir",
    string? NoTlp = null,
    string? NoHp = null,
    string? Email = null,
    DateTime? TglLahir = null,
    string? JnsKomisi = null,
    decimal Komisi = 0m,
    int Aktif = 1);

public sealed record EmployeePointEntryDto(
    long Pid,
    string KodeKaryawan,
    string KodeSumber,
    string NoTransSumber,
    DateTime? TglTrans,
    string Uraian,
    decimal Jml);

public sealed record EmployeeDetailDto(
    EmployeeListItemDto Profile,
    decimal TotalPoinJual,
    int TotalTransaksi,
    decimal TotalOmzet,
    decimal EstimasiKomisi,
    List<EmployeePointEntryDto> RecentPoints);

public sealed record EmployeePointAdjustRequest(
    decimal Jml,
    string Uraian,
    string? NoTransSumber = null);

public sealed record EmployeeBulkCommissionRequest(
    List<string> Codes,
    string JnsKomisi,
    decimal Komisi);

public sealed record ResetPointsRequest(
    List<string> Codes,
    string? Alasan = null);

public sealed record ExtendExpiredRequest(
    List<string> Codes,
    int? AddMonths = 12,
    DateTime? NewExpiredDate = null);

public sealed record CustomerLoyaltyHistoryItemDto(
    string Jenis,
    string NoTrans,
    DateTime? Tanggal,
    string Keterangan,
    decimal Nilai);

public sealed record CustomerLoyaltyHistoryDto(
    string KodePelanggan,
    int SaldoPoin,
    decimal NilaiSatuPoin,
    decimal EstimasiNilaiPoin,
    DateTime? Expired,
    bool IsExpired,
    List<CustomerLoyaltyHistoryItemDto> Entries);

public sealed record LoyaltySettingsDto(
    decimal NilaiPoin,
    decimal MinBeliVoucher,
    int HadiahMember,
    int PoinDariTotalJual,
    string OperatorPoin,
    decimal NominalPoin,
    int PoinBonus,
    int AktifLevel,
    int HrgLevelDgnPersen,
    int IjinUserUpdateDiskon,
    int AktifPromo,
    int PromoVcrAktif,
    decimal PromoVcrMinTrans,
    decimal PromoVcrNominal,
    int PromoVcrMasa);


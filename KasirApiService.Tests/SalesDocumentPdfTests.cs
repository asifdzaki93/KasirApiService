using System.Text;
using KasirApiService.Core.Reports;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using Xunit;

namespace KasirApiService.Tests;

public sealed class SalesDocumentPdfTests
{
    private static readonly DocStoreInfo Store = new("TOKO SIMPOS", "Jl. Merdeka No. 10", "08123456789", "", "Terima kasih", "Barang yang dibeli tidak dapat ditukar");
    private static readonly DocLineItem[] Items =
    [
        new("B001", "Beras Premium 5kg", 2, "SAK", 72000m, 0m, 144000m),
        new("B002", "Minyak Goreng 2L", 3, "BTL", 36000m, 3000m, 105000m)
    ];

    public SalesDocumentPdfTests()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    [Theory]
    [InlineData("a4")]
    [InlineData("a5")]
    [InlineData("half-letter")]
    [InlineData("quarter-letter")]
    public void SalesInvoicePdf_GeneratesValidPdf(string paper)
    {
        var model = new SalesInvoicePdfModel(
            Store, "TS26122700001", "27/12/2026", "14:00", "admin", "Budi Santoso", "Jl. Sudirman 5",
            "Tunai", Items, 249000m, 3000m, 0m, 0m, 0m, 246000m,
            250000m, 0m, 0m, 0m, "", 0m, 4000m, paper);

        var bytes = new SalesInvoicePdfDocument(model).GeneratePdf();
        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(bytes, 0, 5));
    }

    [Fact]
    public void DeliveryNote_Return_And_Deposit_GenerateValidPdf()
    {
        var sj = new DeliveryNotePdfDocument(new DeliveryNotePdfModel(
            Store, "TS26122700001", "27/12/2026", "Budi Santoso", "Jl. Sudirman 5", "081999", "admin", Items, "Kirim pagi", "a4")).GeneratePdf();
        var ret = new SalesReturnPdfDocument(new SalesReturnPdfModel(
            Store, "RJ26122700001", "TS26122700001", "27/12/2026", "admin", "Budi Santoso", "Tunai", [Items[0]], 144000m, "Rusak", "half-letter")).GeneratePdf();
        var dep = new CashierDepositPdfDocument(new CashierDepositPdfModel(
            Store, "SK26122700001", "admin", "27/12/2026", 200000m, 500000m, 0m, 650000m, 50000m, 700000m, 0m,
            0m, 0m, 0m, 0m, 0m, "Aman",
            [new DepositDenomRow(100000m, 6, 600000m, ""), new DepositDenomRow(50000m, 1, 50000m, "")],
            [new DepositDenomRow(50000m, 1, 50000m, "Beli plastik")])).GeneratePdf();

        Assert.Equal("%PDF-", Encoding.ASCII.GetString(sj, 0, 5));
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(ret, 0, 5));
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(dep, 0, 5));
    }

    [Fact]
    public void ToTerbilang_FormatsIndonesianCurrency()
    {
        Assert.Equal("Dua ratus empat puluh enam ribu Rupiah", DocumentPaperHelper.ToTerbilang(246000m));
        Assert.Equal("Nol Rupiah", DocumentPaperHelper.ToTerbilang(0m));
    }
}


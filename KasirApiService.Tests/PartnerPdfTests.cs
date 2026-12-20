using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace KasirApiService.Tests;

public class PartnerPdfTests
{
    public PartnerPdfTests()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    [Fact]
    public void MemberCardPdfDocument_And_ExportDocuments_GenerateValidPdf()
    {
        var customers = new List<CustomerListItemDto>
        {
            new(1, "C0001", "899000111222", "Budi Santoso", "Jl. Pandanaran 1", "Semarang", "024111", "08123456789", "budi@mail.com", null, 500000m, 1, "Member", "Level 2", 125, DateTime.Today, DateTime.Today.AddYears(1), 1, 1, false, 12, 1500000m, 0m, false, false),
            new(2, "C0002", "", "Siti Aminah", "Jl. Pemuda 2", "Semarang", "", "08567890123", "", null, 0m, 1, "Member", "Level 1", 30, DateTime.Today, DateTime.Today.AddDays(15), 1, 1, false, 3, 250000m, 50000m, false, true)
        };
        var suppliers = new List<SupplierListItemDto>
        {
            new(1, "S0001", "GHOFIR", "MAGELANG", "MAGELANG", "", "08111111", "", null, 10000000m, 1, 45, 18, 2500000m, DateTime.Today),
            new(2, "S0002", "UMUM", "", "", "", "", "", null, 0m, 1, 120, 5, 0m, DateTime.Today.AddDays(-10))
        };

        var cardPdf = new MemberCardPdfDocument("MARIZ", customers).GeneratePdf();
        Assert.True(cardPdf.Length > 1000);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(cardPdf, 0, 5));

        var custPdf = new CustomersExportPdfDocument("Daftar Pelanggan", "Admin", customers).GeneratePdf();
        Assert.True(custPdf.Length > 1000);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(custPdf, 0, 5));

        var supPdf = new SuppliersExportPdfDocument("Daftar Pemasok", "Admin", suppliers).GeneratePdf();
        Assert.True(supPdf.Length > 1000);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(supPdf, 0, 5));
    }
}


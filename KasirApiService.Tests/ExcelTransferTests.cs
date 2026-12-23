using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using NPOI.XSSF.UserModel;

namespace KasirApiService.Tests;

public sealed class ExcelTransferTests : IClassFixture<TempFdbFixture>
{
    private readonly TempFdbFixture _fx;

    public ExcelTransferTests(TempFdbFixture fx) => _fx = fx;

    private async Task<string> LoginAdminAsync()
    {
        var resp = await _fx.Client.PostAsJsonAsync("/api/auth/login", new { UsrId = "admin", Password = "admin123" });
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("data").GetProperty("token").GetString()!;
    }

    private async Task<JsonElement> UploadExcelAsync(string token, byte[] bytes, string fileName, string query = "dryRun=true")
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/excel/import?{query}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        form.Add(fileContent, "file", fileName);
        req.Content = form;

        var resp = await _fx.Client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Metadata_And_Template_Return_All_8_Sheets()
    {
        var token = await LoginAdminAsync();

        using var metaReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/excel/metadata");
        metaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var metaResp = await _fx.Client.SendAsync(metaReq);
        metaResp.EnsureSuccessStatusCode();

        var metaJson = await metaResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(metaJson.GetProperty("success").GetBoolean());
        var sheets = metaJson.GetProperty("data").GetProperty("sheets");
        Assert.Equal(8, sheets.GetArrayLength());
        Assert.Equal("Barang", sheets[0].GetProperty("name").GetString());
        Assert.Equal(33, sheets[0].GetProperty("columns").GetArrayLength());

        using var tplReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/excel/template?format=xlsx");
        tplReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var tplResp = await _fx.Client.SendAsync(tplReq);
        tplResp.EnsureSuccessStatusCode();
        var tplBytes = await tplResp.Content.ReadAsByteArrayAsync();
        Assert.True(tplBytes.Length > 2000);
    }

    [Fact]
    public async Task Export_Xlsx_And_Xls_Then_DryRun_Import_RoundTrip_ZeroErrors()
    {
        var token = await LoginAdminAsync();

        // 1. Export XLSX
        using var reqXlsx = new HttpRequestMessage(HttpMethod.Get, "/api/admin/excel/export?format=xlsx");
        reqXlsx.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var respXlsx = await _fx.Client.SendAsync(reqXlsx);
        respXlsx.EnsureSuccessStatusCode();
        var xlsxBytes = await respXlsx.Content.ReadAsByteArrayAsync();
        Assert.True(xlsxBytes.Length > 4000);

        // 2. Export XLS (BIFF8 legacy KASIR.exe compatible)
        using var reqXls = new HttpRequestMessage(HttpMethod.Get, "/api/admin/excel/export?format=xls");
        reqXls.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var respXls = await _fx.Client.SendAsync(reqXls);
        respXls.EnsureSuccessStatusCode();
        var xlsBytes = await respXls.Content.ReadAsByteArrayAsync();
        Assert.True(xlsBytes.Length > 4000);

        // 3. Dry-run import XLSX
        var dryXlsx = await UploadExcelAsync(token, xlsxBytes, "roundtrip.xlsx", "dryRun=true");
        Assert.True(dryXlsx.GetProperty("success").GetBoolean());
        var dataXlsx = dryXlsx.GetProperty("data");
        Assert.True(dataXlsx.GetProperty("dryRun").GetBoolean());
        Assert.Equal(0, dataXlsx.GetProperty("totalErrors").GetInt32());
        Assert.True(dataXlsx.GetProperty("totalUpdated").GetInt32() > 0);
        Assert.Equal(0, dataXlsx.GetProperty("totalInserted").GetInt32());

        // 4. Dry-run import XLS
        var dryXls = await UploadExcelAsync(token, xlsBytes, "roundtrip.xls", "dryRun=true");
        Assert.True(dryXls.GetProperty("success").GetBoolean());
        Assert.Equal(0, dryXls.GetProperty("data").GetProperty("totalErrors").GetInt32());
    }

    [Fact]
    public async Task DryRun_Import_Original_Template_Grosir_Xls_Succeeds()
    {
        var templatePath = @"d:\Program Files (x86)\Software Kasir\_data\_template\Template Grosir.xls";
        if (!File.Exists(templatePath))
            return;

        var token = await LoginAdminAsync();
        var bytes = await File.ReadAllBytesAsync(templatePath);

        var result = await UploadExcelAsync(token, bytes, "Template Grosir.xls", "dryRun=true");
        Assert.True(result.GetProperty("success").GetBoolean());
        var data = result.GetProperty("data");
        Assert.Equal("xls", data.GetProperty("format").GetString());
        Assert.Equal(0, data.GetProperty("totalErrors").GetInt32());
        Assert.True(data.GetProperty("totalRows").GetInt32() > 0);
    }

    [Fact]
    public async Task Commit_Import_Inserts_New_And_Updates_Existing_Safely()
    {
        var token = await LoginAdminAsync();

        // Export hanya sheet Divisi & Barang
        using var expReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/excel/export?sheets=Divisi,Barang&format=xlsx");
        expReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var expResp = await _fx.Client.SendAsync(expReq);
        expResp.EnsureSuccessStatusCode();
        var expBytes = await expResp.Content.ReadAsByteArrayAsync();

        // Modifikasi workbook: tambah 1 Divisi baru & 1 Barang baru di memori
        byte[] modifiedBytes;
        using (var msIn = new MemoryStream(expBytes))
        using (var wb = new XSSFWorkbook(msIn))
        {
            var divSheet = wb.GetSheet("Divisi");
            var newDiv = divSheet.CreateRow(divSheet.LastRowNum + 1);
            newDiv.CreateCell(0).SetCellValue("99");
            newDiv.CreateCell(1).SetCellValue("DIVISI TEST EXCEL");
            newDiv.CreateCell(2).SetCellValue("99");

            var brgSheet = wb.GetSheet("Barang");
            var newBrg = brgSheet.CreateRow(brgSheet.LastRowNum + 1);
            newBrg.CreateCell(0).SetCellValue("EXCELTEST001");
            newBrg.CreateCell(1).SetCellValue("BARANG TEST IMPORT EXCEL");
            newBrg.CreateCell(2).SetCellValue("TEST");
            newBrg.CreateCell(3).SetCellValue("EXCELTEST001");
            newBrg.CreateCell(4).SetCellValue("8991234567890");
            newBrg.CreateCell(5).SetCellValue("PCS");
            newBrg.CreateCell(6).SetCellValue("99");
            newBrg.CreateCell(7).SetCellValue("001");
            newBrg.CreateCell(8).SetCellValue("S0001");
            newBrg.CreateCell(9).SetCellValue("RAK-X");
            newBrg.CreateCell(10).SetCellValue(10000);
            newBrg.CreateCell(11).SetCellValue(25);
            newBrg.CreateCell(12).SetCellValue(12500);
            newBrg.CreateCell(15).SetCellValue(50); // STOK OPNAME -> STOK_AWAL & STOK_AKHIR untuk barang baru

            using var msOut = new MemoryStream();
            wb.Write(msOut, leaveOpen: true);
            modifiedBytes = msOut.ToArray();
        }

        var commitRes = await UploadExcelAsync(token, modifiedBytes, "edited.xlsx", "dryRun=false&sheets=Divisi,Barang");
        Assert.True(commitRes.GetProperty("success").GetBoolean());
        var data = commitRes.GetProperty("data");
        Assert.False(data.GetProperty("dryRun").GetBoolean());
        Assert.Equal(0, data.GetProperty("totalErrors").GetInt32());
        Assert.Equal(2, data.GetProperty("totalInserted").GetInt32());

        // Pastikan barang baru bisa di-query lewat API master items
        using var getReq = new HttpRequestMessage(HttpMethod.Get, "/api/master/items/EXCELTEST001");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var getResp = await _fx.Client.SendAsync(getReq);
        getResp.EnsureSuccessStatusCode();
        var itemJson = await getResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(itemJson.GetProperty("success").GetBoolean());
    }
}


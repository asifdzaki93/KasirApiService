using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Config;
using KasirApiService.Host;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace KasirApiService.Tests;

public sealed class TempFdbFixture : IDisposable
{
    public string TempDbPath { get; }
    public WebApplicationFactory<Program> Factory { get; }
    public HttpClient Client { get; }

    public TempFdbFixture()
    {
        Environment.SetEnvironmentVariable("KASIR_API_HEADLESS", "1");

        var sourceDb = @"d:\Program Files (x86)\Software Kasir\_data\DATA.FDB";
        if (!File.Exists(sourceDb))
            sourceDb = @"c:\Program Files (x86)\Software Kasir\_data\DATA.FDB";
        TempDbPath = Path.Combine(Path.GetTempPath(), $"DATA_TEST_{Guid.NewGuid():N}.FDB");
        File.Copy(sourceDb, TempDbPath, overwrite: true);

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Firebird:DatabaseLoc"] = TempDbPath,
                    ["Firebird:ComputerName"] = "localhost",
                    ["Firebird:Port"] = "3050"
                });
            });
        });

        Client = Factory.CreateClient();
    }

    public void Dispose()
    {
        Client.Dispose();
        Factory.Dispose();
        FbConnection.ClearAllPools();
        try { if (File.Exists(TempDbPath)) File.Delete(TempDbPath); } catch { /* ignore */ }
    }
}

public sealed class IntegrationTests : IClassFixture<TempFdbFixture>
{
    private readonly TempFdbFixture _fx;

    public IntegrationTests(TempFdbFixture fx) => _fx = fx;

    private async Task<string> LoginAsync(string usrId, string password)
    {
        var resp = await _fx.Client.PostAsJsonAsync("/api/auth/login", new { UsrId = usrId, Password = password });
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("success").GetBoolean());
        return json.GetProperty("data").GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task Health_Returns_Connected_Firebird()
    {
        var resp = await _fx.Client.GetAsync("/api/app/health");
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Healthy", json.GetProperty("data").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Login_And_Reports_And_Csv_Work()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        (await _fx.Client.GetAsync("/api/reports/dashboard")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/posisi-stok")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/cash/petty-cash/Kantor")).EnsureSuccessStatusCode();

        var csvResp = await _fx.Client.GetAsync("/api/reports/posisi-stok?format=csv");
        csvResp.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", csvResp.Content.Headers.ContentType?.MediaType);

        (await _fx.Client.GetAsync("/api/reports/trends?granularity=monthly")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/expiring?days=30")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/forecast?lookbackDays=30")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/reminders")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Sale_And_Purchase_Update_Stock_Without_DoubleCount()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        string testCode = $"TAPI-{Guid.NewGuid():N}"[..14];
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = testCode,
            namaBarang = "Produk Uji API",
            barcode = $"899{Random.Shared.Next(100000000, 999999999)}",
            satuan = "PCS",
            hrgBeli = 5000m,
            hrgJual = 8000m,
            stokMin = 1m
        })).EnsureSuccessStatusCode();

        (await _fx.Client.PostAsJsonAsync("/api/pos/sales", new
        {
            kodePelanggan = "Tunai",
            namaPelanggan = "Tunai",
            caraBayar = "Tunai",
            dibayar = 20000m,
            items = new[] { new { kodeBarang = testCode, qty = 2m } }
        })).EnsureSuccessStatusCode();

        (await _fx.Client.PostAsJsonAsync("/api/purchasing/receipts", new
        {
            kodePemasok = "UMUM",
            caraBayar = "Tunai",
            items = new[] { new { kodeBarang = testCode, qty = 5m, hargaBeli = 5000m, hargaJual = 8000m, diskon = 0m } }
        })).EnsureSuccessStatusCode();

        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        await using var conn = new FbConnection(fb.BuildConnectionString());
        await conn.OpenAsync();
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT STOK_AWAL, STOK_MASUK, STOK_KELUAR, STOK_OPNAME, STOK_AKHIR FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = testCode });
        Assert.NotNull(row);
        decimal actual = Convert.ToDecimal(row.STOK_AKHIR ?? 0);
        Assert.True(actual == 3m, $"Expected 3, got {actual} (awal={row.STOK_AWAL}, masuk={row.STOK_MASUK}, keluar={row.STOK_KELUAR}, opname={row.STOK_OPNAME})");

        var kartuCount = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM KARTU_STOK WHERE TRIM(KODE_BARANG) = @K", new { K = testCode });
        Assert.Equal(2, kartuCount);
    }

    [Fact]
    public async Task Rbac_Enforces_UsrMenu_Permissions()
    {
        var adminToken = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        (await _fx.Client.PostAsJsonAsync("/api/admin/users", new
        {
            kodeKaryawan = "K01",
            usrId = "kasir1",
            namaKaryawan = "Kasir Satu",
            usrLevel = "Kasir",
            aktif = 1,
            apiPassword = "pass123"
        })).EnsureSuccessStatusCode();

        (await _fx.Client.PutAsJsonAsync("/api/admin/users/kasir1/menus", new[]
        {
            new { idMenu = "MN0012", tampil = 1 },
            new { idMenu = "MN0126", tampil = 1 }
        })).EnsureSuccessStatusCode();

        var kasirToken = await LoginAsync("kasir1", "pass123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", kasirToken);

        // Allowed via MN0126
        var allowed = await _fx.Client.GetAsync("/api/reports/posisi-stok");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        // Denied because MN0146 is not granted
        var denied = await _fx.Client.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task SafeDelete_SoftDeletes_UsedItem_And_HardDeletes_UnusedItem()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        const string unused = "TEST-DEL-UNUSED";
        const string used = "TEST-DEL-USED";

        (await _fx.Client.PostAsJsonAsync("/api/master/items", new { kodeBarang = unused, namaBarang = "Unused", hrgJual = 1000m })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new { kodeBarang = used, namaBarang = "Used", hrgJual = 1000m })).EnsureSuccessStatusCode();

        (await _fx.Client.PostAsJsonAsync("/api/pos/sales", new
        {
            caraBayar = "Tunai",
            dibayar = 1000m,
            items = new[] { new { kodeBarang = used, qty = 1m } }
        })).EnsureSuccessStatusCode();

        var delUnused = await (await _fx.Client.DeleteAsync($"/api/master/items/{unused}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(delUnused.GetProperty("data").GetProperty("softDeleted").GetBoolean());

        var delUsed = await (await _fx.Client.DeleteAsync($"/api/master/items/{used}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(delUsed.GetProperty("data").GetProperty("softDeleted").GetBoolean());
    }

    [Fact]
    public async Task EndToEnd_PO_Receive_SaleReturn_And_Shift()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        const string code = "TEST-E2E-01";
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = code, namaBarang = "Barang E2E", hrgBeli = 10000m, hrgJual = 15000m
        })).EnsureSuccessStatusCode();

        // 1. PO + Receive (10 units)
        var poResp = await (await _fx.Client.PostAsJsonAsync("/api/purchasing/orders", new
        {
            kodePemasok = "UMUM",
            caraBayar = "Tunai",
            items = new[] { new { kodeBarang = code, qty = 10m, hargaBeli = 10000m, diskon = 0m } }
        })).Content.ReadFromJsonAsync<JsonElement>();
        string poNo = poResp.GetProperty("data").GetProperty("notrans").GetString()!;
        (await _fx.Client.PostAsync($"/api/purchasing/orders/{poNo}/receive", null)).EnsureSuccessStatusCode();

        // 2. Sale (4 units)
        var saleResp = await (await _fx.Client.PostAsJsonAsync("/api/pos/sales", new
        {
            caraBayar = "Tunai",
            dibayar = 60000m,
            items = new[] { new { kodeBarang = code, qty = 4m } }
        })).Content.ReadFromJsonAsync<JsonElement>();
        string saleNo = saleResp.GetProperty("data").GetProperty("notrans").GetString()!;

        // 3. Sale Return (1 unit -> stock becomes 10 - 4 + 1 = 7)
        (await _fx.Client.PostAsJsonAsync("/api/pos/returns", new
        {
            noRefPenjualan = saleNo,
            items = new[] { new { kodeBarang = code, qty = 1m } }
        })).EnsureSuccessStatusCode();

        // 4. Open & Close Shift (SETORAN_KASIR)
        var openResp = await (await _fx.Client.PostAsJsonAsync("/api/cash/deposits/open", new { saldoAwal = 100000m })).Content.ReadFromJsonAsync<JsonElement>();
        string shiftNo = openResp.GetProperty("data").GetProperty("notrans").GetString()!;
        (await _fx.Client.PostAsJsonAsync("/api/cash/deposits", new
        {
            notrans = shiftNo,
            saldoAwal = 100000m,
            jmlSetor = 160000m,
            jmlTransTunai = 60000m,
            denominations = Array.Empty<object>()
        })).EnsureSuccessStatusCode();

        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        await using var conn = new FbConnection(fb.BuildConnectionString());
        await conn.OpenAsync();
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            "SELECT STOK_AKHIR FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = code });
        Assert.Equal(7m, Convert.ToDecimal(row!.STOK_AKHIR ?? 0));
    }

    [Fact]
    public async Task Pagination_And_Filtering_Return_PagedMeta()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        for (int i = 1; i <= 4; i++)
        {
            (await _fx.Client.PostAsJsonAsync("/api/master/items", new
            {
                kodeBarang = $"TEST-PG-{i:D2}",
                namaBarang = $"Paged Item {i:D2}",
                hrgJual = 1000m * i,
                stokMin = 5m
            })).EnsureSuccessStatusCode();
        }

        var page1 = await (await _fx.Client.GetAsync("/api/master/items?q=TEST-PG-&page=1&limit=2&stockStatus=zero&sortBy=kode&sortDir=asc")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(page1.GetProperty("success").GetBoolean());
        Assert.Equal(2, page1.GetProperty("data").GetArrayLength());
        var meta1 = page1.GetProperty("meta");
        Assert.Equal(4, meta1.GetProperty("total").GetInt32());
        Assert.Equal(2, meta1.GetProperty("totalPages").GetInt32());
        Assert.True(meta1.GetProperty("hasMore").GetBoolean());

        var page2 = await (await _fx.Client.GetAsync("/api/master/items?q=TEST-PG-&page=2&limit=2&stockStatus=zero&sortBy=kode&sortDir=asc")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, page2.GetProperty("data").GetArrayLength());
        Assert.False(page2.GetProperty("meta").GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task All_13_Reports_Return_Accurate_Json_And_Csv()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        const string lowCode = "TEST-RPT-LOW";
        const string zeroCode = "TEST-RPT-ZERO";
        const string overCode = "TEST-RPT-OVER";

        // Create 3 distinct items to test low-stock (0 < stok <= min), zero-stock (<= 0), and over-stock (> maks)
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = lowCode, namaBarang = "Produk Laporan Low", satuan = "PCS", divisi = "D1",
            hrgBeli = 10000m, hrgJual = 15000m, stokMin = 10m, stokMaks = 30m
        })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = zeroCode, namaBarang = "Produk Laporan Zero", satuan = "PCS", divisi = "D1",
            hrgBeli = 5000m, hrgJual = 8000m, stokMin = 5m, stokMaks = 20m
        })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = overCode, namaBarang = "Produk Laporan Over", satuan = "PCS", divisi = "D1",
            hrgBeli = 2000m, hrgJual = 4000m, stokMin = 2m, stokMaks = 5m
        })).EnsureSuccessStatusCode();

        // Receive stock: lowCode=8, overCode=12
        (await _fx.Client.PostAsJsonAsync("/api/purchasing/receipts", new
        {
            kodePemasok = "UMUM",
            caraBayar = "Tunai",
            items = new[]
            {
                new { kodeBarang = lowCode, qty = 8m, hargaBeli = 10000m, hargaJual = 15000m, diskon = 0m },
                new { kodeBarang = overCode, qty = 12m, hargaBeli = 2000m, hargaJual = 4000m, diskon = 0m }
            }
        })).EnsureSuccessStatusCode();

        // Sale 4 units of lowCode, then return 1 unit (net qty = 3, net stock = 5)
        var saleResp = await (await _fx.Client.PostAsJsonAsync("/api/pos/sales", new
        {
            caraBayar = "Tunai",
            dibayar = 60000m,
            items = new[] { new { kodeBarang = lowCode, qty = 4m } }
        })).Content.ReadFromJsonAsync<JsonElement>();
        string saleNo = saleResp.GetProperty("data").GetProperty("notrans").GetString()!;

        (await _fx.Client.PostAsJsonAsync("/api/pos/returns", new
        {
            noRefPenjualan = saleNo,
            items = new[] { new { kodeBarang = lowCode, qty = 1m } }
        })).EnsureSuccessStatusCode();

        // Insert a deterministic split Cash + QRIS transaction directly to verify payment & card decomposition
        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        await using (var conn = new FbConnection(fb.BuildConnectionString()))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("""
                INSERT INTO TRANS_JUAL (
                    NOTRANS, TGL_TRANS, JAM_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR,
                    TOTAL_TRANS, JML_BAYAR, NILAI_KARTU, KODE_BANK, JNS_KARTU, ADMIN_KARTU_NILAI, DIBAYAR, TOTALHRGBELI
                ) VALUES (
                    'TS_RPT_QRIS', CURRENT_DATE, CURRENT_TIME, 'Tunai', 'Tunai', 'TS', 'Tunai',
                    50000, 20000, 30000, 'QRIS', 'Debet', 300, 20000, 30000
                )
                """);
        }

        string today = DateTime.Today.ToString("yyyy-MM-dd");
        string[] endpoints =
        [
            $"/api/reports/profit-loss?from={today}&to={today}",
            "/api/reports/posisi-stok",
            $"/api/reports/sales-by-hour?from={today}&to={today}",
            $"/api/reports/sales-by-division?from={today}&to={today}",
            $"/api/reports/sales-by-payment?from={today}&to={today}",
            $"/api/reports/sales-by-card?from={today}&to={today}",
            $"/api/reports/top-items?from={today}&to={today}",
            $"/api/reports/top-revenue?from={today}&to={today}",
            "/api/reports/low-stock",
            "/api/reports/over-stock",
            "/api/reports/zero-stock",
            "/api/reports/dead-stock?days=30",
            "/api/reports/stock-valuation"
        ];

        foreach (var ep in endpoints)
        {
            var jsonResp = await _fx.Client.GetAsync(ep);
            jsonResp.EnsureSuccessStatusCode();
            var doc = await jsonResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(doc.GetProperty("success").GetBoolean(), $"Report failed: {ep}");
            Assert.True(doc.TryGetProperty("meta", out var meta), $"Missing meta: {ep}");
            Assert.False(string.IsNullOrWhiteSpace(meta.GetProperty("reportTitle").GetString()), $"Empty reportTitle: {ep}");

            var csvSep = ep.Contains('?') ? "&" : "?";
            var csvResp = await _fx.Client.GetAsync($"{ep}{csvSep}format=csv");
            csvResp.EnsureSuccessStatusCode();
            Assert.Equal("text/csv", csvResp.Content.Headers.ContentType?.MediaType);
            var csvBytes = await csvResp.Content.ReadAsByteArrayAsync();
            Assert.True(csvBytes.Length >= 3 && csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF, $"Missing UTF-8 BOM: {ep}");
        }

        // Verify profit-loss net-of-return math (Omzet - HPP == Laba)
        var plDoc = await (await _fx.Client.GetAsync($"/api/reports/profit-loss?from={today}&to={today}")).Content.ReadFromJsonAsync<JsonElement>();
        var plRow = plDoc.GetProperty("data")[0];
        decimal omzet = plRow.GetProperty("OMZET_BERSIH").GetDecimal();
        decimal hpp = plRow.GetProperty("TOTAL_HPP").GetDecimal();
        decimal laba = plRow.GetProperty("LABA_KOTOR").GetDecimal();
        Assert.Equal(omzet - hpp, laba);

        // Verify top-items reports net qty = 3 for lowCode (4 sold - 1 returned)
        var topDoc = await (await _fx.Client.GetAsync($"/api/reports/top-items?from={today}&to={today}")).Content.ReadFromJsonAsync<JsonElement>();
        var lowTop = topDoc.GetProperty("data").EnumerateArray().FirstOrDefault(x => x.GetProperty("KODE_BARANG").GetString() == lowCode);
        Assert.Equal(3m, lowTop.GetProperty("QTY_TERJUAL").GetDecimal());

        // Verify sales-by-card contains QRIS and does NOT include pure cash
        var cardDoc = await (await _fx.Client.GetAsync($"/api/reports/sales-by-card?from={today}&to={today}")).Content.ReadFromJsonAsync<JsonElement>();
        var qrisRow = cardDoc.GetProperty("data").EnumerateArray().FirstOrDefault(x => x.GetProperty("JENIS_KARTU").GetString() == "QRIS");
        Assert.Equal(30000m, qrisRow.GetProperty("TOTAL_NILAI").GetDecimal());

        // Verify sales-by-payment decomposes QRIS separately from Cash
        var payDoc = await (await _fx.Client.GetAsync($"/api/reports/sales-by-payment?from={today}&to={today}")).Content.ReadFromJsonAsync<JsonElement>();
        var qrisPay = payDoc.GetProperty("data").EnumerateArray().FirstOrDefault(x => x.GetProperty("CARA_BAYAR").GetString() == "QRIS");
        Assert.Equal(30000m, qrisPay.GetProperty("TOTAL").GetDecimal());

        // Verify low-stock vs zero-stock are strictly disjoint
        var lowDoc = await (await _fx.Client.GetAsync("/api/reports/low-stock")).Content.ReadFromJsonAsync<JsonElement>();
        var zeroDoc = await (await _fx.Client.GetAsync("/api/reports/zero-stock")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(lowDoc.GetProperty("data").EnumerateArray(), x => x.GetProperty("KODE_BARANG").GetString() == lowCode);
        Assert.DoesNotContain(lowDoc.GetProperty("data").EnumerateArray(), x => x.GetProperty("KODE_BARANG").GetString() == zeroCode);
        Assert.Contains(zeroDoc.GetProperty("data").EnumerateArray(), x => x.GetProperty("KODE_BARANG").GetString() == zeroCode);
        Assert.DoesNotContain(zeroDoc.GetProperty("data").EnumerateArray(), x => x.GetProperty("KODE_BARANG").GetString() == lowCode);

        // Verify over-stock contains overCode
        var overDoc = await (await _fx.Client.GetAsync("/api/reports/over-stock")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(overDoc.GetProperty("data").EnumerateArray(), x => x.GetProperty("KODE_BARANG").GetString() == overCode);

        // Verify progressive pagination across pages using snapshot cache
        var pg1 = await (await _fx.Client.GetAsync("/api/reports/posisi-stok?page=1&limit=2")).Content.ReadFromJsonAsync<JsonElement>();
        var pg2 = await (await _fx.Client.GetAsync("/api/reports/posisi-stok?page=2&limit=2")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, pg1.GetProperty("meta").GetProperty("page").GetInt32());
        Assert.Equal(2, pg1.GetProperty("meta").GetProperty("limit").GetInt32());
        Assert.True(pg1.GetProperty("meta").GetProperty("hasMore").GetBoolean());
        Assert.Equal(2, pg2.GetProperty("meta").GetProperty("page").GetInt32());
        var pg1Codes = pg1.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("KODE_BARANG").GetString()).ToHashSet();
        var pg2Codes = pg2.GetProperty("data").EnumerateArray().Select(x => x.GetProperty("KODE_BARANG").GetString()).ToHashSet();
        Assert.Empty(pg1Codes.Intersect(pg2Codes));

        // Verify server-side sorting across cached report dataset & POS sales
        var sortDesc = await (await _fx.Client.GetAsync("/api/reports/posisi-stok?page=1&limit=5&sortBy=col4&sortDir=desc")).Content.ReadFromJsonAsync<JsonElement>();
        var sortAsc = await (await _fx.Client.GetAsync("/api/reports/posisi-stok?page=1&limit=5&sortBy=col4&sortDir=asc")).Content.ReadFromJsonAsync<JsonElement>();
        decimal maxStok = sortDesc.GetProperty("data")[0].GetProperty("STOK_AKHIR").GetDecimal();
        decimal minStok = sortAsc.GetProperty("data")[0].GetProperty("STOK_AKHIR").GetDecimal();
        Assert.True(maxStok >= minStok);

        var salesSort = await _fx.Client.GetAsync($"/api/pos/sales?from={today}&to={today}&sortBy=col5&sortDir=asc");
        salesSort.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task SalesByProduct_Report_And_Drilldown_And_Rbac_Work()
    {
        var adminToken = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        const string soldCode = "TEST-SBP-SOLD";
        const string zeroCode = "TEST-SBP-ZERO";
        const string soldBarcode = "899111222333";

        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = soldCode,
            barcode = soldBarcode,
            namaBarang = "Produk Audit Terjual",
            satuan = "PCS",
            divisi = "D1",
            hrgBeli = 10000m,
            hrgJual = 15000m,
            stokMin = 2m
        })).EnsureSuccessStatusCode();

        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = zeroCode,
            namaBarang = "Produk Audit Kosong",
            satuan = "PCS",
            divisi = "D2",
            hrgBeli = 5000m,
            hrgJual = 9000m,
            stokMin = 2m
        })).EnsureSuccessStatusCode();

        (await _fx.Client.PostAsJsonAsync("/api/purchasing/receipts", new
        {
            kodePemasok = "UMUM",
            caraBayar = "Tunai",
            items = new[]
            {
                new { kodeBarang = soldCode, qty = 10m, hargaBeli = 10000m, hargaJual = 15000m, diskon = 0m }
            }
        })).EnsureSuccessStatusCode();

        var saleResp = await (await _fx.Client.PostAsJsonAsync("/api/pos/sales", new
        {
            caraBayar = "Tunai",
            dibayar = 60000m,
            items = new[] { new { kodeBarang = soldCode, qty = 4m } }
        })).Content.ReadFromJsonAsync<JsonElement>();
        string saleNo = saleResp.GetProperty("data").GetProperty("notrans").GetString()!;

        (await _fx.Client.PostAsJsonAsync("/api/pos/returns", new
        {
            noRefPenjualan = saleNo,
            items = new[] { new { kodeBarang = soldCode, qty = 1m } }
        })).EnsureSuccessStatusCode();

        string today = DateTime.Today.ToString("yyyy-MM-dd");

        // 1. Default excludes zero-sales item and computes accurate net qty / omzet / hpp / laba / margin (refresh=true bypasses 90s base cache after new POS sale)
        var defDoc = await (await _fx.Client.GetAsync($"/api/reports/sales-by-product?from={today}&to={today}&refresh=true")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(defDoc.GetProperty("success").GetBoolean());
        var defRows = defDoc.GetProperty("data").EnumerateArray().ToList();
        var soldRow = defRows.FirstOrDefault(r => r.GetProperty("KODE_BARANG").GetString() == soldCode);
        Assert.Equal(4m, soldRow.GetProperty("QTY_JUAL").GetDecimal());
        Assert.Equal(1m, soldRow.GetProperty("QTY_RETUR").GetDecimal());
        Assert.Equal(3m, soldRow.GetProperty("QTY_BERSIH").GetDecimal());
        Assert.Equal(10000m, soldRow.GetProperty("HRG_BELI").GetDecimal());
        Assert.Equal(15000m, soldRow.GetProperty("HRG_JUAL").GetDecimal());
        Assert.Equal(soldRow.GetProperty("OMZET_BERSIH").GetDecimal() - soldRow.GetProperty("HPP_BERSIH").GetDecimal(), soldRow.GetProperty("LABA_KOTOR").GetDecimal());
        Assert.DoesNotContain(defRows, r => r.GetProperty("KODE_BARANG").GetString() == zeroCode);

        // 2. Search by barcode matches soldCode
        var bcDoc = await (await _fx.Client.GetAsync($"/api/reports/sales-by-product?from={today}&to={today}&q={soldBarcode}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(bcDoc.GetProperty("data").EnumerateArray());
        Assert.Equal(soldCode, bcDoc.GetProperty("data")[0].GetProperty("KODE_BARANG").GetString());

        // 3. includeZeroSales=true includes zeroCode filtered by division D2
        var zeroDoc = await (await _fx.Client.GetAsync($"/api/reports/sales-by-product?from={today}&to={today}&divisi=D2&includeZeroSales=true")).Content.ReadFromJsonAsync<JsonElement>();
        var zeroRow = zeroDoc.GetProperty("data").EnumerateArray().FirstOrDefault(r => r.GetProperty("KODE_BARANG").GetString() == zeroCode);
        Assert.Equal("0 Jual", zeroRow.GetProperty("STATUS").GetString());
        Assert.Equal(0m, zeroRow.GetProperty("QTY_BERSIH").GetDecimal());

        // 4. Sort and CSV export with UTF-8 BOM
        var csvResp = await _fx.Client.GetAsync($"/api/reports/sales-by-product?from={today}&to={today}&sortBy=col5&sortDir=desc&format=csv");
        csvResp.EnsureSuccessStatusCode();
        Assert.Equal("text/csv", csvResp.Content.Headers.ContentType?.MediaType);
        var csvBytes = await csvResp.Content.ReadAsByteArrayAsync();
        Assert.True(csvBytes.Length >= 3 && csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF);

        // 5. Drill-down endpoint returns both sale (Jual) and return (Retur) lines
        var ddDoc = await (await _fx.Client.GetAsync($"/api/reports/sales-by-product/{soldCode}/transactions?from={today}&to={today}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(ddDoc.GetProperty("success").GetBoolean());
        var sum = ddDoc.GetProperty("data").GetProperty("summary");
        Assert.Equal(4m, sum.GetProperty("qtyJual").GetDecimal());
        Assert.Equal(1m, sum.GetProperty("qtyRetur").GetDecimal());
        Assert.Equal(3m, sum.GetProperty("qtyBersih").GetDecimal());
        Assert.Equal(10000m, sum.GetProperty("hrgBeli").GetDecimal());
        Assert.Equal(15000m, sum.GetProperty("hrgJual").GetDecimal());
        var txs = ddDoc.GetProperty("data").GetProperty("transactions").EnumerateArray().ToList();
        Assert.Contains(txs, t => t.GetProperty("tipe").GetString() == "Jual");
        Assert.Contains(txs, t => t.GetProperty("tipe").GetString() == "Retur");

        // 6. RBAC MN0089 denies unauthorized user with 403
        (await _fx.Client.PostAsJsonAsync("/api/admin/users", new
        {
            kodeKaryawan = "K99",
            usrId = "no_sbp",
            namaKaryawan = "No SBP Access",
            usrLevel = "Kasir",
            aktif = 1,
            apiPassword = "pass123"
        })).EnsureSuccessStatusCode();
        (await _fx.Client.PutAsJsonAsync("/api/admin/users/no_sbp/menus", new[]
        {
            new { idMenu = "MN0126", tampil = 1 }
        })).EnsureSuccessStatusCode();

        var limitedToken = await LoginAsync("no_sbp", "pass123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", limitedToken);
        var forbidden = await _fx.Client.GetAsync($"/api/reports/sales-by-product?from={today}&to={today}");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var forbiddenDd = await _fx.Client.GetAsync($"/api/reports/sales-by-product/{soldCode}/transactions?from={today}&to={today}");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenDd.StatusCode);

        // Restore admin header for subsequent tests
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
    }

    [Fact]
    public async Task CategoryPie_And_GroupFilter_And_Col3Sorting_Work_Across_Reports()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        await using (var conn = new FbConnection(fb.BuildConnectionString()))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("UPDATE OR INSERT INTO DIVISI (KODE_DIVISI, NAMA_DIVISI) VALUES ('DPIE', 'Divisi Pie') MATCHING (KODE_DIVISI)");
            await conn.ExecuteAsync("UPDATE OR INSERT INTO KELOMPOK (KODE_KELOMPOK, NAMA_KELOMPOK, KODE_DIVISI) VALUES ('KPIE1', 'Kelompok Satu', 'DPIE') MATCHING (KODE_KELOMPOK)");
            await conn.ExecuteAsync("UPDATE OR INSERT INTO KELOMPOK (KODE_KELOMPOK, NAMA_KELOMPOK, KODE_DIVISI) VALUES ('KPIE2', 'Kelompok Dua', 'DPIE') MATCHING (KODE_KELOMPOK)");
        }

        const string item1 = "TEST-PIE-01";
        const string item2 = "TEST-PIE-02";
        const string itemZero = "TEST-PIE-ZERO";

        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = item1, namaBarang = "Item Pie Satu", satuan = "PCS", divisi = "DPIE", kelompok = "KPIE1",
            hrgBeli = 5000m, hrgJual = 10000m, stokMin = 10m, stokMaks = 15m
        })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = item2, namaBarang = "Item Pie Dua", satuan = "PCS", divisi = "DPIE", kelompok = "KPIE2",
            hrgBeli = 8000m, hrgJual = 12000m, stokMin = 2m, stokMaks = 5m
        })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = itemZero, namaBarang = "Item Pie Zero", satuan = "PCS", divisi = "DPIE", kelompok = "KPIE1",
            hrgBeli = 2000m, hrgJual = 4000m, stokMin = 2m, stokMaks = 10m
        })).EnsureSuccessStatusCode();

        // Receive stock: item1=5 (low-stock <= 10), item2=10 (over-stock > 5)
        (await _fx.Client.PostAsJsonAsync("/api/purchasing/receipts", new
        {
            kodePemasok = "UMUM",
            caraBayar = "Tunai",
            items = new[]
            {
                new { kodeBarang = item1, qty = 5m, hargaBeli = 5000m, hargaJual = 10000m, diskon = 0m },
                new { kodeBarang = item2, qty = 10m, hargaBeli = 8000m, hargaJual = 12000m, diskon = 0m }
            }
        })).EnsureSuccessStatusCode();

        // Sell 2 of item1 (net stock 3, still low-stock) and 1 of item2 (net stock 9, still over-stock)
        (await _fx.Client.PostAsJsonAsync("/api/pos/sales", new
        {
            caraBayar = "Tunai",
            dibayar = 40000m,
            items = new[]
            {
                new { kodeBarang = item1, qty = 2m },
                new { kodeBarang = item2, qty = 1m }
            }
        })).EnsureSuccessStatusCode();

        string today = DateTime.Today.ToString("yyyy-MM-dd");
        string[] pieEndpoints =
        [
            $"/api/reports/profit-loss?from={today}&to={today}&divisi=DPIE",
            "/api/reports/posisi-stok?divisi=DPIE",
            $"/api/reports/sales-by-product?from={today}&to={today}&divisi=DPIE",
            "/api/reports/low-stock?divisi=DPIE",
            "/api/reports/over-stock?divisi=DPIE",
            "/api/reports/zero-stock?divisi=DPIE",
            "/api/reports/dead-stock?days=30&divisi=DPIE",
            "/api/reports/stock-valuation?divisi=DPIE"
        ];

        foreach (var ep in pieEndpoints)
        {
            var resp = await _fx.Client.GetAsync(ep);
            resp.EnsureSuccessStatusCode();
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(doc.GetProperty("success").GetBoolean(), $"Failed: {ep}");
            var pie = doc.GetProperty("meta").GetProperty("categoryPie").EnumerateArray().ToList();
            Assert.True(pie.Count <= 8, $"Too many pie slices in {ep}: {pie.Count}");
            Assert.All(pie, s => Assert.True(s.GetProperty("value").GetDecimal() > 0m, $"Zero/negative slice in {ep}"));
        }

        // Profit-loss scoped by divisi=DPIE & kelompok=KPIE1 still shows BOTH KPIE1 & KPIE2 in pie chart!
        var plFiltered = await (await _fx.Client.GetAsync($"/api/reports/profit-loss?from={today}&to={today}&divisi=DPIE&kelompok=KPIE1")).Content.ReadFromJsonAsync<JsonElement>();
        var plPieKeys = plFiltered.GetProperty("meta").GetProperty("categoryPie").EnumerateArray().Select(s => s.GetProperty("key").GetString()).ToList();
        Assert.Contains("KPIE1", plPieKeys);
        Assert.Contains("KPIE2", plPieKeys);
        // KPI Omzet reflects ONLY KPIE1 (2 * 10000 = Rp 20.000)
        Assert.Equal(20000m, plFiltered.GetProperty("data")[0].GetProperty("OMZET_BERSIH").GetDecimal());

        // Top items filtered by kelompok=KPIE1 only contains item1 and includes MARGIN_PERSEN
        var topFiltered = await (await _fx.Client.GetAsync($"/api/reports/top-items?from={today}&to={today}&divisi=DPIE&kelompok=KPIE1&sortBy=col3&sortDir=desc")).Content.ReadFromJsonAsync<JsonElement>();
        var topRows = topFiltered.GetProperty("data").EnumerateArray().ToList();
        Assert.Single(topRows);
        Assert.Equal(item1, topRows[0].GetProperty("KODE_BARANG").GetString());
        Assert.Equal(50m, topRows[0].GetProperty("MARGIN_PERSEN").GetDecimal());

        // Verify replacement col3 sorting succeeds on stock reports
        (await _fx.Client.GetAsync("/api/reports/posisi-stok?divisi=DPIE&sortBy=col3&sortDir=desc")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/low-stock?divisi=DPIE&sortBy=col3&sortDir=asc")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/over-stock?divisi=DPIE&sortBy=col3&sortDir=asc")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/zero-stock?divisi=DPIE&sortBy=col3&sortDir=asc")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/dead-stock?days=30&divisi=DPIE&sortBy=col3&sortDir=desc")).EnsureSuccessStatusCode();
        (await _fx.Client.GetAsync("/api/reports/stock-valuation?divisi=DPIE&sortBy=col3&sortDir=desc")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task All_15_Pdf_Reports_Return_Valid_Pdf_And_Enforce_Rbac()
    {
        var adminToken = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        string today = DateTime.Today.ToString("yyyy-MM-dd");
        string[] pdfEndpoints =
        [
            $"/api/reports/pdf/sales-detail?from={today}&to={today}",
            $"/api/reports/pdf/profit-loss?from={today}&to={today}",
            "/api/reports/pdf/posisi-stok",
            $"/api/reports/pdf/sales-by-hour?from={today}&to={today}",
            $"/api/reports/pdf/sales-by-division?from={today}&to={today}",
            $"/api/reports/pdf/sales-by-payment?from={today}&to={today}",
            $"/api/reports/pdf/sales-by-card?from={today}&to={today}",
            $"/api/reports/pdf/sales-by-product?from={today}&to={today}",
            $"/api/reports/pdf/top-items?from={today}&to={today}",
            $"/api/reports/pdf/top-revenue?from={today}&to={today}",
            "/api/reports/pdf/low-stock",
            "/api/reports/pdf/over-stock",
            "/api/reports/pdf/zero-stock",
            "/api/reports/pdf/dead-stock?days=30",
            "/api/reports/pdf/stock-valuation"
        ];

        foreach (var ep in pdfEndpoints)
        {
            var resp = await _fx.Client.GetAsync(ep);
            resp.EnsureSuccessStatusCode();
            Assert.Equal("application/pdf", resp.Content.Headers.ContentType?.MediaType);
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            Assert.True(bytes.Length > 500, $"PDF too small for {ep}: {bytes.Length} bytes");
            // Magic header %PDF-
            Assert.Equal((byte)'%', bytes[0]);
            Assert.Equal((byte)'P', bytes[1]);
            Assert.Equal((byte)'D', bytes[2]);
            Assert.Equal((byte)'F', bytes[3]);
            Assert.Equal((byte)'-', bytes[4]);
        }

        // Verify unknown report key returns 404
        var notFound = await _fx.Client.GetAsync("/api/reports/pdf/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        // Verify RBAC denies unauthorized user on PDF endpoints
        (await _fx.Client.PostAsJsonAsync("/api/admin/users", new
        {
            kodeKaryawan = "K98",
            usrId = "no_pdf",
            namaKaryawan = "No PDF Access",
            usrLevel = "Kasir",
            aktif = 1,
            apiPassword = "pass123"
        })).EnsureSuccessStatusCode();
        (await _fx.Client.PutAsJsonAsync("/api/admin/users/no_pdf/menus", new[]
        {
            new { idMenu = "MN0126", tampil = 1 }
        })).EnsureSuccessStatusCode();

        var limitedToken = await LoginAsync("no_pdf", "pass123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", limitedToken);

        Assert.Equal(HttpStatusCode.OK, (await _fx.Client.GetAsync("/api/reports/pdf/posisi-stok")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _fx.Client.GetAsync($"/api/reports/pdf/sales-detail?from={today}&to={today}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _fx.Client.GetAsync($"/api/reports/pdf/profit-loss?from={today}&to={today}")).StatusCode);

        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
    }

    [Fact]
    public async Task ItemImage_Stores_And_Serves_Binary_Blob_Safely()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        const string code = "TEST-IMG-BLOB";
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = code,
            namaBarang = "Produk Uji Gambar BLOB",
            hrgBeli = 1000m,
            hrgJual = 2000m
        })).EnsureSuccessStatusCode();

        // 1x1 PNG valid bytes
        byte[] pngBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", "test.png");

        var uploadResp = await _fx.Client.PostAsync($"/api/master/items/{code}/image", form);
        uploadResp.EnsureSuccessStatusCode();

        // GET /api/master/items?q=... must NOT fail with BLOB TRIM and must return string URL with ?fallback=none&v=
        var listDoc = await (await _fx.Client.GetAsync($"/api/master/items?q={code}")).Content.ReadFromJsonAsync<JsonElement>();
        var listImgUrl = listDoc.GetProperty("data")[0].GetProperty("GAMBAR").GetString();
        Assert.NotNull(listImgUrl);
        Assert.StartsWith($"/api/master/items/{code}/image?fallback=none", listImgUrl);

        // GET /api/master/items/{kode} must return string URL (not raw base64 BLOB)
        var detailDoc = await (await _fx.Client.GetAsync($"/api/master/items/{code}")).Content.ReadFromJsonAsync<JsonElement>();
        var detailImgUrl = detailDoc.GetProperty("data").GetProperty("item").GetProperty("GAMBAR").GetString();
        Assert.NotNull(detailImgUrl);
        Assert.StartsWith($"/api/master/items/{code}/image?fallback=none", detailImgUrl);

        // GET /api/master/items/{kode}/image must serve optimized JPEG from disk cache
        var imgResp = await _fx.Client.GetAsync($"/api/master/items/{code}/image");
        imgResp.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", imgResp.Content.Headers.ContentType?.MediaType);
        var returnedBytes = await imgResp.Content.ReadAsByteArrayAsync();
        Assert.True(returnedBytes.Length > 2 && returnedBytes[0] == 0xFF && returnedBytes[1] == 0xD8);

        // Verify Firebird BLOB stays NULL (custom uploads live on disk to prevent .FDB bloat)
        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        await using var conn = new FbConnection(fb.BuildConnectionString());
        await conn.OpenAsync();
        var storedBlob = await conn.ExecuteScalarAsync<byte[]?>(
            "SELECT FIRST 1 GAMBAR FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = code });
        Assert.Null(storedBlob);

        // DELETE /api/master/items/{kode}/image removes custom file and returns 404 on next fetch
        var delImg = await _fx.Client.DeleteAsync($"/api/master/items/{code}/image");
        delImg.EnsureSuccessStatusCode();
        var afterDelResp = await _fx.Client.GetAsync($"/api/master/items/{code}/image");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, afterDelResp.StatusCode);
    }

    [Fact]
    public async Task MasterItem_FullParity_Plu_Pricing_Units_Guards_Summary()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Setup divisi, kelompok, satuan, rak uji
        (await _fx.Client.PostAsJsonAsync("/api/master/divisions", new { kodeDivisi = "99", namaDivisi = "Divisi Uji" })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/groups", new { kodeKelompok = "999", namaKelompok = "Kelompok Uji", kodeDivisi = "99" })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/units", new { kodeSatuan = "TUJI", namaSatuan = "Satuan Uji" })).EnsureSuccessStatusCode();
        (await _fx.Client.PostAsJsonAsync("/api/master/racks", new { kodeRak = "R99", namaRak = "Rak Uji" })).EnsureSuccessStatusCode();

        // Next PLU must follow 2+3+5 = 10-digit KASIR.exe format
        var pluDoc = await (await _fx.Client.GetAsync("/api/master/items/next-plu?divisi=99&kelompok=999")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("9999900001", pluDoc.GetProperty("data").GetProperty("kodeBarang").GetString());
        Assert.Equal("00001", pluDoc.GetProperty("data").GetProperty("kodeCari").GetString());

        // Create item with empty KodeBarang -> auto-PLU + full metadata + flags
        var createResp = await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = "",
            namaBarang = "Barang Paritas Uji",
            barcode2 = "8991234567890",
            divisi = "99",
            kelompok = "999",
            satuan = "TUJI",
            kodeRak = "R99",
            jenis = "Barang Gabungan",
            thnProduksi = "2026",
            jmlReorder = 5m,
            hrgBeli = 10000m,
            hrgJual = 12500m,
            stokMin = 2m,
            stokMaks = 50m,
            cekFisik = 1,
            dptVoucher = 1,
            stPoin = 1,
            poin = 2,
            poinPenukaran = 10,
            komisi = 500,
            konsinyasi = 1,
            keterangan = "Catatan uji paritas"
        });
        createResp.EnsureSuccessStatusCode();
        var createJson = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        string plu = createJson.GetProperty("data").GetProperty("kodeBarang").GetString()!;
        Assert.Equal("9999900001", plu);

        // Verify BID > 0, MARGIN == 25.00, HPP == 10000, flags in Firebird
        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        await using var conn = new FbConnection(fb.BuildConnectionString());
        await conn.OpenAsync();
        var dbRow = await conn.QueryFirstAsync<dynamic>(
            "SELECT BID, KODE_CARI, MARGIN, HPP, JENIS, CEKFISIK, DPT_VOUCHER, STPOIN, KONSINYASI, STOK_AWAL, STOK_AKHIR, TGLUPDATE, JAMUPDATE FROM BARANG WHERE TRIM(KODE_BARANG) = @K",
            new { K = plu });
        Assert.True(Convert.ToInt32(dbRow.BID) > 0);
        Assert.Equal("00001", Convert.ToString(dbRow.KODE_CARI)?.Trim());
        Assert.Equal(25m, Convert.ToDecimal(dbRow.MARGIN));
        Assert.Equal(10000m, Convert.ToDecimal(dbRow.HPP));
        Assert.Equal("Barang Gabungan", Convert.ToString(dbRow.JENIS)?.Trim());
        Assert.Equal(1, Convert.ToInt32(dbRow.CEKFISIK));
        Assert.Equal(1, Convert.ToInt32(dbRow.KONSINYASI));
        Assert.NotNull(dbRow.TGLUPDATE);
        Assert.NotNull(dbRow.JAMUPDATE);

        // Update must NOT overwrite STOK_AWAL/STOK_AKHIR/HPP
        await conn.ExecuteAsync("UPDATE BARANG SET STOK_AWAL = 7, STOK_AKHIR = 7, HPP = 9800 WHERE TRIM(KODE_BARANG) = @K", new { K = plu });
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = plu,
            namaBarang = "Barang Paritas Uji Update",
            barcode = plu,
            barcode2 = "8991234567890",
            divisi = "99",
            kelompok = "999",
            satuan = "TUJI",
            kodeRak = "R99",
            jenis = "Barang Gabungan",
            hrgBeli = 11000m,
            hrgJual = 13200m,
            konsinyasi = 1
        })).EnsureSuccessStatusCode();
        var afterUpd = await conn.QueryFirstAsync<dynamic>(
            "SELECT STOK_AWAL, STOK_AKHIR, HPP, MARGIN FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = plu });
        Assert.Equal(7m, Convert.ToDecimal(afterUpd.STOK_AWAL));
        Assert.Equal(7m, Convert.ToDecimal(afterUpd.STOK_AKHIR));
        Assert.Equal(9800m, Convert.ToDecimal(afterUpd.HPP));
        Assert.Equal(20m, Convert.ToDecimal(afterUpd.MARGIN));

        // Duplicate barcode across items -> 409 Conflict
        var dupResp = await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = "TEST-DUP-BC",
            namaBarang = "Dup Barcode",
            barcode2 = "8991234567890"
        });
        Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);

        // Save full 5-level & 5-tier pricing
        (await _fx.Client.PutAsJsonAsync($"/api/master/items/{plu}/pricing", new
        {
            margin1 = 5m, levelHrg1 = 12540m,
            margin2 = 10m, levelHrg2 = 11880m,
            margin3 = 12m, levelHrg3 = 11616m,
            margin4 = 15m, levelHrg4 = 11220m,
            margin5 = 18m, levelHrg5 = 10824m,
            hrgTingkat1Min = 1, hrgTingkat1Max = 5, hrgTingkat1 = 13000,
            hrgTingkat2Min = 6, hrgTingkat2Max = 11, hrgTingkat2 = 12500,
            hrgTingkat3Min = 12, hrgTingkat3Max = 23, hrgTingkat3 = 12000,
            hrgTingkat4Min = 24, hrgTingkat4Max = 47, hrgTingkat4 = 11500,
            hrgTingkat5Min = 48, hrgTingkat5Max = 999, hrgTingkat5 = 11000
        })).EnsureSuccessStatusCode();
        var priceRow = await conn.QueryFirstAsync<dynamic>(
            "SELECT MARGIN5, LEVELHRG5, HTINGKAT4MIN, HRGTINGKAT4, HTINGKAT5MAX, HRGTINGKAT5 FROM BARANG WHERE TRIM(KODE_BARANG) = @K", new { K = plu });
        Assert.Equal(18m, Convert.ToDecimal(priceRow.MARGIN5));
        Assert.Equal(10824m, Convert.ToDecimal(priceRow.LEVELHRG5));
        Assert.Equal(24, Convert.ToInt32(priceRow.HTINGKAT4MIN));
        Assert.Equal(11500, Convert.ToInt32(priceRow.HRGTINGKAT4));
        Assert.Equal(999, Convert.ToInt32(priceRow.HTINGKAT5MAX));
        Assert.Equal(11000, Convert.ToInt32(priceRow.HRGTINGKAT5));

        // Multi-unit add + duplicate barcode conflict + delete
        (await _fx.Client.PostAsJsonAsync($"/api/master/items/{plu}/units", new
        {
            kodeSatuan = "DUS",
            jmlKonversi = 12,
            hrgPersatuan = 11500m,
            sBarcode = "8990000099999"
        })).EnsureSuccessStatusCode();
        var dupUnit = await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = "TEST-DUP-SBAR",
            namaBarang = "Dup SBarcode",
            barcode2 = "8990000099999"
        });
        Assert.Equal(HttpStatusCode.Conflict, dupUnit.StatusCode);

        // Summary KPI matches filter
        var sumDoc = await (await _fx.Client.GetAsync("/api/master/items/summary?divisi=99&konsinyasi=1")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, sumDoc.GetProperty("data").GetProperty("totalSku").GetInt32());
        Assert.Equal(1, sumDoc.GetProperty("data").GetProperty("konsinyasiCount").GetInt32());
        Assert.Equal(68600m, sumDoc.GetProperty("data").GetProperty("totalAssetHpp").GetDecimal()); // 7 * 9800

        // Reference delete guards reject while used by BARANG
        Assert.Equal(HttpStatusCode.Conflict, (await _fx.Client.DeleteAsync("/api/master/divisions/99")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _fx.Client.DeleteAsync("/api/master/groups/999")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _fx.Client.DeleteAsync("/api/master/units/TUJI")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _fx.Client.DeleteAsync("/api/master/racks/R99")).StatusCode);

        // Hard delete item cleans up units, bundle, stok_barang_gudang, then refs can be deleted
        (await _fx.Client.DeleteAsync($"/api/master/items/{plu}")).EnsureSuccessStatusCode();
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM KONVERSI_SATUAN WHERE TRIM(KODE_BARANG) = @K", new { K = plu }));
        Assert.Equal(HttpStatusCode.OK, (await _fx.Client.DeleteAsync("/api/master/racks/R99")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _fx.Client.DeleteAsync("/api/master/units/TUJI")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _fx.Client.DeleteAsync("/api/master/groups/999")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _fx.Client.DeleteAsync("/api/master/divisions/99")).StatusCode);
    }

    [Fact]
    public async Task MasterCatalog_Lookups_AtomicSave_Scanner_ETag_Compression_And_SaleInvalidation_Work()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1. /api/master/lookups returns all 5 reference collections & invalidates instantly on write
        var lookupDoc1 = await (await _fx.Client.GetAsync("/api/master/lookups")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(lookupDoc1.GetProperty("success").GetBoolean());
        Assert.True(lookupDoc1.GetProperty("data").TryGetProperty("divisions", out _));
        Assert.True(lookupDoc1.GetProperty("data").TryGetProperty("groups", out _));
        Assert.True(lookupDoc1.GetProperty("data").TryGetProperty("units", out _));
        Assert.True(lookupDoc1.GetProperty("data").TryGetProperty("racks", out _));
        Assert.True(lookupDoc1.GetProperty("data").TryGetProperty("suppliers", out _));

        (await _fx.Client.PostAsJsonAsync("/api/master/racks", new { kodeRak = "R88", namaRak = "Rak Android" })).EnsureSuccessStatusCode();
        var lookupDoc2 = await (await _fx.Client.GetAsync("/api/master/lookups")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(lookupDoc2.GetProperty("data").GetProperty("racks").EnumerateArray(),
            x => x.GetProperty("kode").GetString() == "R88");

        // 2. Atomic 1-request save (item + 5 levels + 5 tiers + units + bundleComponents)
        const string code = "TEST-ATOMIC-01";
        var saveResp = await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = code,
            namaBarang = "Produk Atomik Uji",
            barcode = code,
            barcode2 = "8997777000011",
            satuan = "PCS",
            kodeRak = "R88",
            jenis = "Barang Gabungan",
            hrgBeli = 5000m,
            hrgJual = 10000m,
            pricing = new
            {
                margin1 = 5m, levelHrg1 = 9500m,
                margin2 = 10m, levelHrg2 = 9000m,
                margin3 = 0m, levelHrg3 = 0m,
                margin4 = 0m, levelHrg4 = 0m,
                margin5 = 0m, levelHrg5 = 0m,
                hrgTingkat1Min = 6, hrgTingkat1Max = 11, hrgTingkat1 = 9200,
                hrgTingkat2Min = 12, hrgTingkat2Max = 99, hrgTingkat2 = 8800
            },
            units = new[]
            {
                new { kodeSatuan = "DUS", jmlKonversi = 12, hrgPersatuan = 8500m, sBarcode = "8997777000123" }
            },
            bundleComponents = new[]
            {
                new { kodeBarang = "TEST-API-001", jml = 1m }
            }
        });
        saveResp.EnsureSuccessStatusCode();

        // 3. Scanner O(1): PLU, BARCODE2, SBARCODE (DUS), and 404
        var scanPlu = await (await _fx.Client.GetAsync($"/api/master/items/scan/{code}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PLU", scanPlu.GetProperty("data").GetProperty("matchSource").GetString());
        Assert.Equal(9500m, scanPlu.GetProperty("data").GetProperty("levels")[0].GetProperty("price").GetDecimal());

        var scanEan = await (await _fx.Client.GetAsync("/api/master/items/scan/8997777000011")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("BARCODE2", scanEan.GetProperty("data").GetProperty("matchSource").GetString());
        Assert.Equal(code, scanEan.GetProperty("data").GetProperty("kodeBarang").GetString());

        var scanUnit = await (await _fx.Client.GetAsync("/api/master/items/scan/8997777000123")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("SBARCODE", scanUnit.GetProperty("data").GetProperty("matchSource").GetString());
        Assert.Equal("DUS", scanUnit.GetProperty("data").GetProperty("satuanJual").GetString());
        Assert.Equal(12, scanUnit.GetProperty("data").GetProperty("jmlKonversi").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await _fx.Client.GetAsync("/api/master/items/scan/NO-SUCH-CODE")).StatusCode);

        // 4. ETag & 304 Not Modified on image endpoint
        byte[] pngBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        using (var form = new MultipartFormDataContent())
        {
            var fc = new ByteArrayContent(pngBytes);
            fc.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(fc, "file", "a.png");
            (await _fx.Client.PostAsync($"/api/master/items/{code}/image", form)).EnsureSuccessStatusCode();
        }

        var img1 = await _fx.Client.GetAsync($"/api/master/items/{code}/image");
        img1.EnsureSuccessStatusCode();
        Assert.NotNull(img1.Headers.ETag);
        using (var req304 = new HttpRequestMessage(HttpMethod.Get, $"/api/master/items/{code}/image"))
        {
            req304.Headers.IfNoneMatch.Add(img1.Headers.ETag);
            var img2 = await _fx.Client.SendAsync(req304);
            Assert.Equal(HttpStatusCode.NotModified, img2.StatusCode);
        }

        // 5. Response compression request succeeds
        using (var compReq = new HttpRequestMessage(HttpMethod.Get, "/api/master/items?page=1&limit=30"))
        {
            compReq.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));
            compReq.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
            var compResp = await _fx.Client.SendAsync(compReq);
            compResp.EnsureSuccessStatusCode();
        }

        // 6. POS sale immediately invalidates catalog cache without ?refresh=true
        var beforeSale = await (await _fx.Client.GetAsync($"/api/master/items?q={code}")).Content.ReadFromJsonAsync<JsonElement>();
        decimal stokBefore = beforeSale.GetProperty("data")[0].GetProperty("STOK_AKHIR").GetDecimal();

        (await _fx.Client.PostAsJsonAsync("/api/pos/sales", new
        {
            caraBayar = "Tunai",
            dibayar = 20000m,
            items = new[] { new { kodeBarang = code, qty = 2m } }
        })).EnsureSuccessStatusCode();

        var afterSale = await (await _fx.Client.GetAsync($"/api/master/items?q={code}")).Content.ReadFromJsonAsync<JsonElement>();
        decimal stokAfter = afterSale.GetProperty("data")[0].GetProperty("STOK_AKHIR").GetDecimal();
        Assert.Equal(stokBefore - 2m, stokAfter);

        // Cleanup rack (soft-deleted item remains for POS history)
        Assert.Equal(HttpStatusCode.OK, (await _fx.Client.DeleteAsync($"/api/master/items/{code}")).StatusCode);
    }

    [Fact]
    public async Task AiAnalystChat_EndToEnd_FirebirdQueries_Work()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        async Task<JsonElement> AskAsync(string message)
        {
            var resp = await _fx.Client.PostAsJsonAsync("/api/ai/analyst/chat", new
            {
                message,
                periodDays = 30,
                leadTimeDays = 5
            });
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.IsSuccessStatusCode, $"Prompt '{message}' failed ({(int)resp.StatusCode}): {body}");
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean(), $"Prompt '{message}' returned success=false: {body}");
            return doc.RootElement.GetProperty("data").Clone();
        }

        // 1. Date query
        var dateData = await AskAsync("Sekarang tanggal berapa?");
        var dateCard = dateData.GetProperty("card");
        Assert.False(string.IsNullOrWhiteSpace(dateCard.GetProperty("verifiedFacts").GetString()));
        Assert.Equal(0, dateCard.GetProperty("kpis").GetArrayLength());

        // 2. Mutation refusal guard
        var refuseData = await AskAsync("Ubah stok barang A jadi 0 sekarang");
        var refuseCard = refuseData.GetProperty("card");
        Assert.True(refuseCard.GetProperty("isMutationRefused").GetBoolean());

        // 3. Reorder & low stock suggestions
        var reorderData = await AskAsync("Cek barang yang stoknya menipis dan buatkan saran belanja PO");
        var reorderCard = reorderData.GetProperty("card");
        Assert.False(string.IsNullOrWhiteSpace(reorderCard.GetProperty("verifiedFacts").GetString()));

        // 4. Sales & profit summary
        var salesData = await AskAsync("Bagaimana penjualan dan untung hari ini?");
        var salesCard = salesData.GetProperty("card");
        Assert.False(string.IsNullOrWhiteSpace(salesCard.GetProperty("verifiedFacts").GetString()));

        // 5. Receivables & payables (must exclude Bilyet Giro)
        var rpData = await AskAsync("Cek piutang pelanggan dan hutang pemasok yang jatuh tempo");
        var rpCard = rpData.GetProperty("card");
        var rpFacts = rpCard.GetProperty("verifiedFacts").GetString() ?? "";
        Assert.False(string.IsNullOrWhiteSpace(rpFacts));
        Assert.DoesNotContain("giro", rpFacts, StringComparison.OrdinalIgnoreCase);

        // 6. Stock opname progress
        var opData = await AskAsync("Cek hasil stok opname terbaru");
        var opCard = opData.GetProperty("card");
        Assert.True(opCard.GetProperty("showOpnameAction").GetBoolean());

        // 7. Data health audit
        var healthData = await AskAsync("Cek barang yang stoknya minus atau harga modalnya masih kosong");
        var healthCard = healthData.GetProperty("card");
        Assert.False(string.IsNullOrWhiteSpace(healthCard.GetProperty("verifiedFacts").GetString()));
    }

    [Fact]
    public async Task EnsureReceiptMasters_UsesOfficialPlu_SupplierPrefixS_AndCreatesGroupOnce()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var grpName = $"Furnitur AI {Guid.NewGuid():N}"[..22];
        var resp = await _fx.Client.PostAsJsonAsync("/api/ai/receipt/ensure-masters", new
        {
            createSupplier = true,
            supplierName = "Toko Furnitur Test",
            supplierAddress = "Jl. Test",
            supplierPhone = "024123456",
            newItems = new[]
            {
                new { tempId = "t1", namaBarang = "Kursi Kantor AI 1", satuan = "PCS", hrgBeli = 150000m, createGroup = true, newGroupName = grpName },
                new { tempId = "t2", namaBarang = "Meja Kerja AI 2", satuan = "PCS", hrgBeli = 500000m, createGroup = true, newGroupName = grpName }
            }
        });

        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, body);
        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");

        // Supplier code follows Master Barang S0001+ convention
        var supKode = data.GetProperty("kodePemasok").GetString() ?? "";
        Assert.StartsWith("S", supKode, StringComparison.OrdinalIgnoreCase);

        // Exactly ONE new KELOMPOK created for both items sharing NewGroupName
        var createdGroups = data.GetProperty("createdGroups");
        Assert.Equal(1, createdGroups.GetArrayLength());
        var grpKode = createdGroups[0].GetProperty("kodeKelompok").GetString() ?? "";

        // Both items share the official group and follow sequential numeric PLU (DDKKKSSSSS)
        var items = data.GetProperty("createdItems");
        Assert.Equal(2, items.GetArrayLength());
        var plu1 = items[0].GetProperty("kodeBarang").GetString() ?? "";
        var plu2 = items[1].GetProperty("kodeBarang").GetString() ?? "";
        Assert.Equal(grpKode, items[0].GetProperty("kodeKelompok").GetString());
        Assert.Equal(grpKode, items[1].GetProperty("kodeKelompok").GetString());
        Assert.True(plu1.All(char.IsDigit) && plu1.Length >= 10, $"PLU1 invalid: {plu1}");
        Assert.True(plu2.All(char.IsDigit) && plu2.Length >= 10, $"PLU2 invalid: {plu2}");
        Assert.Equal(long.Parse(plu1) + 1, long.Parse(plu2));
    }

    [Fact]
    public async Task PosTopItems_FiltersByKonsinyasiAndPemasok()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var tag = Guid.NewGuid().ToString("N")[..8];
        var supCode = $"SK{tag}"[..10];
        var konsiCode = $"KN-{tag}";
        var regularCode = $"RG-{tag}";

        (await _fx.Client.PostAsJsonAsync("/api/master/suppliers", new
        {
            kodePemasok = supCode,
            namaPemasok = $"Supplier Konsi {tag}"
        })).EnsureSuccessStatusCode();

        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = konsiCode,
            namaBarang = $"Produk Konsinyasi Uji {tag}",
            barcode = $"899{Random.Shared.Next(100000000, 999999999)}",
            satuan = "PCS",
            pemasok = supCode,
            hrgBeli = 5000m,
            hrgJual = 7500m,
            konsinyasi = 1,
            aktif = 1
        })).EnsureSuccessStatusCode();

        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = regularCode,
            namaBarang = $"Produk Reguler Uji {tag}",
            barcode = $"899{Random.Shared.Next(100000000, 999999999)}",
            satuan = "PCS",
            pemasok = supCode,
            hrgBeli = 4000m,
            hrgJual = 6000m,
            konsinyasi = 0,
            aktif = 1
        })).EnsureSuccessStatusCode();

        // Filter konsinyasi=1 must return ONLY KONSINYASI=1 items
        var konsiResp = await _fx.Client.GetAsync("/api/pos/top-items?limit=100&days=30&konsinyasi=1");
        konsiResp.EnsureSuccessStatusCode();
        using var konsiDoc = JsonDocument.Parse(await konsiResp.Content.ReadAsStringAsync());
        var konsiArr = konsiDoc.RootElement.GetProperty("data");
        Assert.True(konsiArr.GetArrayLength() >= 1);
        foreach (var el in konsiArr.EnumerateArray())
        {
            Assert.Equal(1, el.GetProperty("KONSINYASI").GetInt32());
            Assert.NotEqual(regularCode, el.GetProperty("KODE_BARANG").GetString());
        }

        // Filter konsinyasi=1 & pemasok=supCode must return only our consignment item
        var supResp = await _fx.Client.GetAsync($"/api/pos/top-items?limit=50&days=30&konsinyasi=1&pemasok={Uri.EscapeDataString(supCode)}");
        supResp.EnsureSuccessStatusCode();
        using var supDoc = JsonDocument.Parse(await supResp.Content.ReadAsStringAsync());
        var supArr = supDoc.RootElement.GetProperty("data");
        Assert.Equal(1, supArr.GetArrayLength());
        Assert.Equal(konsiCode, supArr[0].GetProperty("KODE_BARANG").GetString());
        Assert.Equal(1, supArr[0].GetProperty("KONSINYASI").GetInt32());
    }

    [Fact]
    public async Task Consignment_EnsureMasters_Receive_Documents_And_Pdf_Work()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var tag = Guid.NewGuid().ToString("N")[..8];
        var ensureResp = await _fx.Client.PostAsJsonAsync("/api/ai/receipt/ensure-masters", new
        {
            createSupplier = true,
            supplierName = $"Penitip PDF {tag}",
            newItems = new[]
            {
                new { tempId = "c1", namaBarang = $"Kue Konsi {tag}", satuan = "BOX", hrgBeli = 10000m, hrgJual = 15000m, konsinyasi = 1 }
            }
        });
        ensureResp.EnsureSuccessStatusCode();
        using var ensureDoc = JsonDocument.Parse(await ensureResp.Content.ReadAsStringAsync());
        var ensureData = ensureDoc.RootElement.GetProperty("data");
        var supKode = ensureData.GetProperty("kodePemasok").GetString()!;
        var itemKode = ensureData.GetProperty("createdItems")[0].GetProperty("kodeBarang").GetString()!;

        // Scan must report konsinyasi == 1
        var scanResp = await _fx.Client.GetAsync($"/api/master/items/scan/{Uri.EscapeDataString(itemKode)}");
        scanResp.EnsureSuccessStatusCode();
        using var scanDoc = JsonDocument.Parse(await scanResp.Content.ReadAsStringAsync());
        Assert.Equal(1, scanDoc.RootElement.GetProperty("data").GetProperty("konsinyasi").GetInt32());

        // Receive consignment with updated sell price
        var recResp = await _fx.Client.PostAsJsonAsync("/api/purchasing/consignments/receive", new
        {
            kodePemasok = supKode,
            kodeGudang = "GD01",
            keterangan = $"Titipan Uji {tag}",
            updateHarga = true,
            items = new[]
            {
                new { kodeBarang = itemKode, qty = 5m, hargaBeli = 11000m, hargaJual = 17500m }
            }
        });
        recResp.EnsureSuccessStatusCode();
        using var recDoc = JsonDocument.Parse(await recResp.Content.ReadAsStringAsync());
        var notrans = recDoc.RootElement.GetProperty("data").GetProperty("notrans").GetString()!;
        Assert.StartsWith("KN", notrans);

        // Verify sell price updated in scan
        var scanAfter = await _fx.Client.GetAsync($"/api/master/items/scan/{Uri.EscapeDataString(itemKode)}?refresh=true");
        scanAfter.EnsureSuccessStatusCode();
        using var scanAfterDoc = JsonDocument.Parse(await scanAfter.Content.ReadAsStringAsync());
        Assert.Equal(17500m, scanAfterDoc.RootElement.GetProperty("data").GetProperty("hrgJualDasar").GetDecimal());

        // Verify documents list contains KN document
        var today = DateTime.Today.ToString("yyyy-MM-dd");
        var listResp = await _fx.Client.GetAsync($"/api/purchasing/consignments/documents?from={today}&to={today}");
        listResp.EnsureSuccessStatusCode();
        using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
        Assert.Contains(listDoc.RootElement.GetProperty("data").EnumerateArray(),
            x => string.Equals(x.GetProperty("NOTRANS").GetString(), notrans, StringComparison.OrdinalIgnoreCase));

        // Verify PDF endpoint returns valid %PDF- bytes
        var pdfResp = await _fx.Client.GetAsync($"/api/purchasing/consignments/documents/{Uri.EscapeDataString(notrans)}/pdf");
        pdfResp.EnsureSuccessStatusCode();
        Assert.Equal("application/pdf", pdfResp.Content.Headers.ContentType?.MediaType);
        var bytes = await pdfResp.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 500);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(bytes, 0, 5));
    }

    [Fact]
    public async Task UtilityEndpoints_PreserveUserPassword_SyncStockTable_Periods_Counts_And_RejectTraversal()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        await using var conn = new FbConnection(new FirebirdSettings { DatabaseLoc = _fx.TempDbPath }.BuildConnectionString());
        await conn.OpenAsync();

        // 1. Seed a user with a distinctive KASIR.exe PSW and update via POST /api/admin/users
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO USR_DATA (KODE_KARYAWAN, USR_ID, NAMA_KARYAWAN, PSW, USR_LEVEL, AKTIF)
            VALUES ('E999', 'TSTUSR', 'User Uji Lama', 'KASIR_EXE_ORIGINAL_PSW', 'Kasir', 1)
            MATCHING (KODE_KARYAWAN, USR_ID)
            """);

        var updResp = await _fx.Client.PostAsJsonAsync("/api/admin/users", new
        {
            kodeKaryawan = "E999",
            usrId = "TSTUSR",
            namaKaryawan = "User Uji Baru",
            usrLevel = "Supervisor",
            aktif = 1
        });
        updResp.EnsureSuccessStatusCode();

        var pswAfter = await conn.ExecuteScalarAsync<string>("SELECT TRIM(PSW) FROM USR_DATA WHERE UPPER(TRIM(USR_ID)) = 'TSTUSR'");
        var lvlAfter = await conn.ExecuteScalarAsync<string>("SELECT TRIM(USR_LEVEL) FROM USR_DATA WHERE UPPER(TRIM(USR_ID)) = 'TSTUSR'");
        Assert.Equal("KASIR_EXE_ORIGINAL_PSW", pswAfter);
        Assert.Equal("Supervisor", lvlAfter);

        // 2. sync-final-stock must use STOK_BARANG_GUDANG (not nonexistent GUDANG_STOK)
        var utilResp = await _fx.Client.PostAsJsonAsync("/api/admin/utility/inventory", new
        {
            actions = new[] { "sync-final-stock" }
        });
        utilResp.EnsureSuccessStatusCode();

        // 3. Periods & Excel sheet counts return 200 OK
        (await _fx.Client.GetAsync("/api/admin/periods")).EnsureSuccessStatusCode();
        var cntResp = await _fx.Client.GetAsync("/api/admin/excel/counts");
        cntResp.EnsureSuccessStatusCode();
        using var cntDoc = JsonDocument.Parse(await cntResp.Content.ReadAsStringAsync());
        Assert.True(cntDoc.RootElement.GetProperty("data").TryGetProperty("barang", out _));
        Assert.True(cntDoc.RootElement.GetProperty("data").TryGetProperty("satuan", out _));

        // 4. Backups list + path traversal rejection
        (await _fx.Client.GetAsync("/api/admin/backups")).EnsureSuccessStatusCode();
        var trav = await _fx.Client.GetAsync("/api/admin/backups/..%5Cappsettings.json/download");
        Assert.Equal(HttpStatusCode.NotFound, trav.StatusCode);
        var travDel = await _fx.Client.DeleteAsync("/api/admin/backups/..%5Cappsettings.json");
        Assert.Equal(HttpStatusCode.NotFound, travDel.StatusCode);
    }

    [Fact]
    public async Task AutoNumbering_AllEntities_MatchKasirExePatterns_And_AutoGenerateOnBlankCode()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        async Task<string> GetNextAsync(string path)
        {
            var r = await _fx.Client.GetAsync(path);
            r.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("data").GetProperty("nextCode").GetString()!;
        }

        var supNext = await GetNextAsync("/api/master/suppliers/next-code");
        var custNext = await GetNextAsync("/api/master/customers/next-code");
        var empNext = await GetNextAsync("/api/master/employees/next-code");
        var divNext = await GetNextAsync("/api/master/divisions/next-code");
        var grpNext = await GetNextAsync("/api/master/groups/next-code");
        var rakNext = await GetNextAsync("/api/master/racks/next-code");
        var cabNext = await GetNextAsync("/api/master/branches/next-code");
        var gdNext = await GetNextAsync("/api/master/warehouses/next-code");
        var svNext = await GetNextAsync("/api/master/services/next-code");
        var prNext = await GetNextAsync("/api/inventory/promos/next-code");
        var vrNext = await GetNextAsync("/api/inventory/vouchers/next-code");

        var ym = DateTime.Today.ToString("yyyyMM");
        Assert.Matches(@"^S\d{4,}$", supNext);
        Assert.Matches(@"^C\d{4,}$", custNext);
        Assert.Matches(@"^E\d{4,}$", empNext);
        Assert.Matches(@"^\d{2,}$", divNext);
        Assert.Matches(@"^\d{3,}$", grpNext);
        Assert.Matches(@"^\d{3,}$", rakNext);
        Assert.Matches(@"^\d{3,}$", cabNext);
        Assert.Matches(@"^GD\d{2,}$", gdNext);
        Assert.Matches(@"^SV\d{4,}$", svNext);
        Assert.Matches($@"^PR{ym}\d{{5}}$", prNext);
        Assert.Matches($@"^VR{ym}\d{{5}}$", vrNext);

        // Blank-code POST auto-generates matching KASIR.exe pattern & increments sequentially
        var s1 = await _fx.Client.PostAsJsonAsync("/api/master/suppliers", new { kodePemasok = "", namaPemasok = "Sup Auto 1" });
        s1.EnsureSuccessStatusCode();
        var s2 = await _fx.Client.PostAsJsonAsync("/api/master/suppliers", new { kodePemasok = "", namaPemasok = "Sup Auto 2" });
        s2.EnsureSuccessStatusCode();
        var supAfter = await GetNextAsync("/api/master/suppliers/next-code");
        Assert.NotEqual(supNext, supAfter);

        var c1 = await _fx.Client.PostAsJsonAsync("/api/master/customers", new { kodePelanggan = "", namaPelanggan = "Pel Auto 1" });
        c1.EnsureSuccessStatusCode();
        Assert.NotEqual(custNext, await GetNextAsync("/api/master/customers/next-code"));

        var e1 = await _fx.Client.PostAsJsonAsync("/api/master/employees", new { kodeKaryawan = "", namaKaryawan = "Kar Auto 1" });
        e1.EnsureSuccessStatusCode();
        Assert.NotEqual(empNext, await GetNextAsync("/api/master/employees/next-code"));

        var d1 = await _fx.Client.PostAsJsonAsync("/api/master/divisions", new { kodeDivisi = "", namaDivisi = "Div Auto" });
        d1.EnsureSuccessStatusCode();
        Assert.NotEqual(divNext, await GetNextAsync("/api/master/divisions/next-code"));

        var r1 = await _fx.Client.PostAsJsonAsync("/api/master/racks", new { kodeRak = "", namaRak = "Rak Auto" });
        r1.EnsureSuccessStatusCode();
        Assert.NotEqual(rakNext, await GetNextAsync("/api/master/racks/next-code"));

        var v1 = await _fx.Client.PostAsJsonAsync("/api/inventory/vouchers", new
        {
            kodeVoucher = "",
            nilai = 10000m,
            tglMulai = DateTime.Today,
            tglAkhir = DateTime.Today.AddDays(30),
            jml = 1,
            status = 1
        });
        v1.EnsureSuccessStatusCode();
        using var vDoc = JsonDocument.Parse(await v1.Content.ReadAsStringAsync());
        Assert.Equal(vrNext, vDoc.RootElement.GetProperty("data").GetProperty("kodeVoucher").GetString());
        Assert.NotEqual(vrNext, await GetNextAsync("/api/inventory/vouchers/next-code"));
    }

    [Fact]
    public async Task Banks_AutoSeedsQris_AndPreservesCustomRate_AndReceiptPayloadIncludesNamaBank()
    {
        // Delete any existing QRIS row first to test auto-seed deterministically
        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        await using (var conn = new FbConnection(fb.BuildConnectionString()))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("DELETE FROM BANK WHERE UPPER(TRIM(KODE_BANK)) = 'QRIS' OR UPPER(TRIM(NAMA_BANK)) CONTAINING 'QRIS'");
        }

        // First GET auto-seeds QRIS with default BI MDR 0.7%
        var bResp1 = await _fx.Client.GetAsync("/api/master/banks");
        bResp1.EnsureSuccessStatusCode();
        using var bDoc1 = JsonDocument.Parse(await bResp1.Content.ReadAsStringAsync());
        var qris1 = bDoc1.RootElement.GetProperty("data").EnumerateArray()
            .FirstOrDefault(x => string.Equals(x.GetProperty("KODE_BANK").GetString()?.Trim(), "QRIS", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(JsonValueKind.Object, qris1.ValueKind);
        Assert.Equal(0.7m, qris1.GetProperty("BIAYA_ADMIN").GetDecimal());

        // Customizing rate via POST /api/master/banks must NOT be overwritten by subsequent GET
        var updResp = await _fx.Client.PostAsJsonAsync("/api/master/banks", new
        {
            kodeBank = "QRIS",
            namaBank = "QRIS",
            biayaAdmin = "0.5"
        });
        updResp.EnsureSuccessStatusCode();

        var bResp2 = await _fx.Client.GetAsync("/api/master/banks");
        bResp2.EnsureSuccessStatusCode();
        using var bDoc2 = JsonDocument.Parse(await bResp2.Content.ReadAsStringAsync());
        var qris2 = bDoc2.RootElement.GetProperty("data").EnumerateArray()
            .First(x => string.Equals(x.GetProperty("KODE_BANK").GetString()?.Trim(), "QRIS", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0.5m, qris2.GetProperty("BIAYA_ADMIN").GetDecimal());

        // Verify receipt-payload includes namaBank and ADMIN_KARTU_PERSEN (clean up synthetic row afterwards)
        try
        {
            await using (var conn = new FbConnection(fb.BuildConnectionString()))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = 'TS_QRIS_RCPT'");
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL (
                        NOTRANS, TGL_TRANS, JAM_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR,
                        TOTAL_TRANS, JML_BAYAR, NILAI_KARTU, KODE_BANK, JNS_KARTU, ADMIN_KARTU_PERSEN, ADMIN_KARTU_NILAI, DIBAYAR, TOTALHRGBELI
                    ) VALUES (
                        'TS_QRIS_RCPT', CURRENT_DATE, CURRENT_TIME, 'Tunai', 'Tunai', 'TS', 'Tunai',
                        56392, 0, 56392, 'QRIS', 'Debet', 0.7, 392, 0, 40000
                    )
                    """);
            }

            var rcptResp = await _fx.Client.GetAsync("/api/pos/sales/TS_QRIS_RCPT/receipt-payload");
            rcptResp.EnsureSuccessStatusCode();
            using var rcptDoc = JsonDocument.Parse(await rcptResp.Content.ReadAsStringAsync());
            var rcptData = rcptDoc.RootElement.GetProperty("data");
            Assert.Equal("QRIS", rcptData.GetProperty("namaBank").GetString());
            Assert.Equal(0.7m, rcptData.GetProperty("transaction").GetProperty("ADMIN_KARTU_PERSEN").GetDecimal());
            Assert.Equal(392m, rcptData.GetProperty("transaction").GetProperty("ADMIN_KARTU_NILAI").GetDecimal());
        }
        finally
        {
            await using var conn = new FbConnection(fb.BuildConnectionString());
            await conn.OpenAsync();
            await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = 'TS_QRIS_RCPT'");
        }
    }

    [Fact]
    public async Task References_RoundTrip_AllKasirExeFields_Safely()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Divisions: KODE_INDEX
        (await _fx.Client.PostAsJsonAsync("/api/master/divisions", new { kodeDivisi = "T1", namaDivisi = "Div Test", kodeIndex = "IDX1" })).EnsureSuccessStatusCode();
        var divs = (await _fx.Client.GetFromJsonAsync<JsonElement>("/api/master/divisions")).GetProperty("data").EnumerateArray().ToList();
        var dRow = divs.First(x => x.GetProperty("KODE_DIVISI").GetString() == "T1");
        Assert.Equal("IDX1", dRow.GetProperty("KODE_INDEX").GetString());

        // Groups: KODE_DIVISI + KODE_INDEX + NAMA_DIVISI
        (await _fx.Client.PostAsJsonAsync("/api/master/groups", new { kodeKelompok = "T99", namaKelompok = "Grp Test", kodeDivisi = "T1", kodeIndex = "G99" })).EnsureSuccessStatusCode();
        var grps = (await _fx.Client.GetFromJsonAsync<JsonElement>("/api/master/groups")).GetProperty("data").EnumerateArray().ToList();
        var gRow = grps.First(x => x.GetProperty("KODE_KELOMPOK").GetString() == "T99");
        Assert.Equal("T1", gRow.GetProperty("KODE_DIVISI").GetString());
        Assert.Equal("Div Test", gRow.GetProperty("NAMA_DIVISI").GetString());
        Assert.Equal("G99", gRow.GetProperty("KODE_INDEX").GetString());

        // Warehouses: KETERANGAN + GUDANG_JUAL (numeric/bool)
        (await _fx.Client.PostAsJsonAsync("/api/master/warehouses", new { kodeGudang = "GDT1", namaGudang = "Gudang Test", keterangan = "Rak Belakang", gudangJual = 0 })).EnsureSuccessStatusCode();
        var whs = (await _fx.Client.GetFromJsonAsync<JsonElement>("/api/master/warehouses")).GetProperty("data").EnumerateArray().ToList();
        var wRow = whs.First(x => x.GetProperty("KODE_GUDANG").GetString() == "GDT1");
        Assert.Equal("Rak Belakang", wRow.GetProperty("KETERANGAN").GetString());
        Assert.Equal(0, wRow.GetProperty("GUDANG_JUAL").GetInt32());

        // Racks: KETERANGAN
        (await _fx.Client.PostAsJsonAsync("/api/master/racks", new { kodeRak = "RT1", namaRak = "Rak Test", keterangan = "Lorong 2" })).EnsureSuccessStatusCode();
        var rks = (await _fx.Client.GetFromJsonAsync<JsonElement>("/api/master/racks")).GetProperty("data").EnumerateArray().ToList();
        var rRow = rks.First(x => x.GetProperty("KODE_RAK").GetString() == "RT1");
        Assert.Equal("Lorong 2", rRow.GetProperty("KETERANGAN").GetString());

        // Banks: BIAYA_ADMIN accepted as JSON number
        (await _fx.Client.PostAsJsonAsync("/api/master/banks", new { kodeBank = "TBNK", namaBank = "Bank Test", biayaAdmin = 1.75 })).EnsureSuccessStatusCode();
        var bnks = (await _fx.Client.GetFromJsonAsync<JsonElement>("/api/master/banks")).GetProperty("data").EnumerateArray().ToList();
        var bRow = bnks.First(x => x.GetProperty("KODE_BANK").GetString() == "TBNK");
        Assert.Equal(1.75m, bRow.GetProperty("BIAYA_ADMIN").GetDecimal());

        // Branches: ALAMAT + AKTIF
        (await _fx.Client.PostAsJsonAsync("/api/master/branches", new { kodeCabang = "CBT1", namaCabang = "Cabang Test", alamat = "Jl. Merdeka 10", aktif = 0 })).EnsureSuccessStatusCode();
        var brs = (await _fx.Client.GetFromJsonAsync<JsonElement>("/api/master/branches")).GetProperty("data").EnumerateArray().ToList();
        var brRow = brs.First(x => x.GetProperty("KODE_CABANG").GetString() == "CBT1");
        Assert.Equal("Jl. Merdeka 10", brRow.GetProperty("ALAMAT").GetString());
        Assert.Equal(0, brRow.GetProperty("AKTIF").GetInt32());

        // Services: KETERANGAN + BIAYA + AKTIF
        (await _fx.Client.PostAsJsonAsync("/api/master/services", new { kodeService = "SVT1", namaService = "Jasa Test", keterangan = "Garansi 7 hari", biaya = 25000, aktif = 0 })).EnsureSuccessStatusCode();
        var svs = (await _fx.Client.GetFromJsonAsync<JsonElement>("/api/master/services")).GetProperty("data").EnumerateArray().ToList();
        var sRow = svs.First(x => x.GetProperty("KODE_SERVICE").GetString() == "SVT1");
        Assert.Equal("Garansi 7 hari", sRow.GetProperty("KETERANGAN").GetString());
        Assert.Equal(25000m, sRow.GetProperty("BIAYA").GetDecimal());
        Assert.Equal(0, sRow.GetProperty("AKTIF").GetInt32());
    }

    [Fact]
    public async Task Settings_AdminBankRounding_RoundTrips_WithoutAlteringDbSchema()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var save = await _fx.Client.PutAsJsonAsync("/api/admin/settings", new Dictionary<string, string?>
        {
            ["bulatkanAdminBank"] = "1",
            ["pembulatanAdminBank"] = "500",
            ["modePembulatanAdminBank"] = "TERDEKAT"
        });
        save.EnsureSuccessStatusCode();

        var get = await _fx.Client.GetFromJsonAsync<JsonElement>("/api/app/settings");
        var d = get.GetProperty("data");
        Assert.Equal("1", d.GetProperty("bulatkanAdminBank").GetString());
        Assert.Equal("500", d.GetProperty("pembulatanAdminBank").GetString());
        Assert.Equal("TERDEKAT", d.GetProperty("modePembulatanAdminBank").GetString());
    }

    [Fact]
    public async Task PosSales_SplitPayment_ComputesExactCashAndNonCashKpi_WithAdminAndQris()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        var testDate = new DateTime(2099, 1, 15);
        const string no = "TS_SPLIT_KPI_1";
        try
        {
            await using (var conn = new FbConnection(fb.BuildConnectionString()))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @No", new { No = no });
                await conn.ExecuteAsync("""
                    UPDATE OR INSERT INTO BANK (KODE_BANK, NAMA_BANK, BIAYA_ADMIN)
                    VALUES ('QRIS', 'QRIS', 0.7) MATCHING (KODE_BANK)
                    """);
                // Split payment: Total 100.300 = Tunai 50.000 + QRIS 50.300 (Pokok 50.000 + Admin 300).
                // JML_BAYAR ditulis 100.300 seperti perilaku PosService untuk transaksi lunas!
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL (
                        NOTRANS, TGL_TRANS, JAM_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR,
                        TOTAL_TRANS, TOTAL_KREDIT, JML_BAYAR, DIBAYAR, NILAI_KARTU, KODE_BANK, JNS_KARTU,
                        ADMIN_KARTU_PERSEN, ADMIN_KARTU_NILAI, STATUS_TERBAYAR, TOTALHRGBELI
                    ) VALUES (
                        @No, @Tgl, CURRENT_TIME, 'Tunai', 'Tunai', 'TS', 'Tunai',
                        100300, 0, 100300, 50000, 50300, 'QRIS', 'Debet',
                        0.7, 300, 1, 70000
                    )
                    """, new { No = no, Tgl = testDate });
            }

            var salesResp = await _fx.Client.GetFromJsonAsync<JsonElement>("/api/pos/sales?from=2099-01-15&to=2099-01-15&limit=20");
            var meta = salesResp.GetProperty("meta");
            Assert.Equal(100300m, meta.GetProperty("totalPenjualan").GetDecimal());
            Assert.Equal(50000m, meta.GetProperty("totalTunai").GetDecimal());
            Assert.Equal(1, meta.GetProperty("countTunai").GetInt32());
            Assert.Equal(50300m, meta.GetProperty("totalNonTunai").GetDecimal());
            Assert.Equal(1, meta.GetProperty("countNonTunai").GetInt32());
            Assert.Equal(50300m, meta.GetProperty("totalQris").GetDecimal());
            Assert.Equal(1, meta.GetProperty("countQris").GetInt32());
            Assert.Equal(300m, meta.GetProperty("totalAdminKartu").GetDecimal());
            Assert.Equal(50000m, meta.GetProperty("totalPokokKartu").GetDecimal());
            Assert.Equal(352m, meta.GetProperty("estMdrKartu").GetDecimal()); // 0.7% * 50300 = 352.1 -> 352
            Assert.Equal(49948m, meta.GetProperty("estMasukBank").GetDecimal());

            // Pastikan sales-by-payment tidak double-count JML_BAYAR ke Tunai
            var payResp = await _fx.Client.GetFromJsonAsync<JsonElement>("/api/reports/sales-by-payment?from=2099-01-15&to=2099-01-15");
            var payRows = payResp.GetProperty("data").EnumerateArray().ToList();
            var tunaiRow = payRows.First(r => r.GetProperty("CARA_BAYAR").GetString() == "Tunai (Cash)");
            var qrisRow = payRows.First(r => r.GetProperty("CARA_BAYAR").GetString() == "QRIS");
            Assert.Equal(50000m, tunaiRow.GetProperty("TOTAL").GetDecimal());
            Assert.Equal(50300m, qrisRow.GetProperty("TOTAL").GetDecimal());
        }
        finally
        {
            await using var conn = new FbConnection(fb.BuildConnectionString());
            await conn.OpenAsync();
            await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @No", new { No = no });
        }
    }

    [Fact]
    public async Task ReportSalesByCard_ReturnsPokokAdminBrutoAndEstMasukBank()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        var testDate = new DateTime(2099, 1, 16);
        const string no = "TS_CARD_RPT_1";
        try
        {
            await using (var conn = new FbConnection(fb.BuildConnectionString()))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @No", new { No = no });
                await conn.ExecuteAsync("""
                    UPDATE OR INSERT INTO BANK (KODE_BANK, NAMA_BANK, BIAYA_ADMIN)
                    VALUES ('QRIS', 'QRIS', 0.7) MATCHING (KODE_BANK)
                    """);
                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL (
                        NOTRANS, TGL_TRANS, JAM_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR,
                        TOTAL_TRANS, TOTAL_KREDIT, JML_BAYAR, DIBAYAR, NILAI_KARTU, KODE_BANK, JNS_KARTU,
                        ADMIN_KARTU_PERSEN, ADMIN_KARTU_NILAI, STATUS_TERBAYAR, TOTALHRGBELI
                    ) VALUES (
                        @No, @Tgl, CURRENT_TIME, 'Tunai', 'Tunai', 'TS', 'Tunai',
                        32300, 0, 32300, 0, 32300, 'QRIS', 'Debet',
                        0.7, 300, 1, 20000
                    )
                    """, new { No = no, Tgl = testDate });
            }

            var resp = await _fx.Client.GetFromJsonAsync<JsonElement>("/api/reports/sales-by-card?from=2099-01-16&to=2099-01-16");
            var rows = resp.GetProperty("data").EnumerateArray().ToList();
            Assert.Single(rows);
            var row = rows[0];
            Assert.Equal("QRIS", row.GetProperty("JENIS_KARTU").GetString());
            Assert.Equal(32000m, row.GetProperty("POKOK_BELANJA").GetDecimal());
            Assert.Equal(300m, row.GetProperty("BIAYA_ADMIN").GetDecimal());
            Assert.Equal(32300m, row.GetProperty("TOTAL_NILAI").GetDecimal());
            Assert.Equal(226m, row.GetProperty("EST_MDR").GetDecimal()); // 0.7% * 32300 = 226.1 -> 226
            Assert.Equal(32074m, row.GetProperty("EST_MASUK_BANK").GetDecimal());

            var meta = resp.GetProperty("meta");
            Assert.Equal("Total Bruto (Gesek/Scan)", meta.GetProperty("kpi1Title").GetString());
            Assert.Equal("Komposisi QRIS vs EDC", meta.GetProperty("kpi2Title").GetString());
            Assert.Equal("Admin Bank (Ditagih)", meta.GetProperty("kpi3Title").GetString());
            Assert.Equal("Est. Masuk Rekening", meta.GetProperty("kpi4Title").GetString());
        }
        finally
        {
            await using var conn = new FbConnection(fb.BuildConnectionString());
            await conn.OpenAsync();
            await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @No", new { No = no });
        }
    }

    [Fact]
    public async Task DepositSettleBank_PostsThreeEntriesAtomically_MatchesNetBankAndBlocksDuplicate()
    {
        var token = await LoginAsync("admin", "admin123");
        _fx.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var fb = new FirebirdSettings { DatabaseLoc = _fx.TempDbPath };
        const string shiftNo = "SK_SETTLE_T1";
        const string saleNo = "TS_SETTLE_T1";
        try
        {
            await using (var conn = new FbConnection(fb.BuildConnectionString()))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DELETE FROM PETTY_CASH WHERE UPPER(TRIM(NOINVOICE)) = @No", new { No = shiftNo });
                await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @No", new { No = saleNo });
                await conn.ExecuteAsync("DELETE FROM SETORAN_KASIR WHERE TRIM(NOTRANS) = @No", new { No = shiftNo });

                await conn.ExecuteAsync("""
                    INSERT INTO SETORAN_KASIR (NOTRANS, KODE_KARYAWAN, TGL_MASUK, TGL_KELUAR, JAM_MASUK, JAM_KELUAR, SALDO_AWAL, JML_SETOR, JML_TRANS_TUNAI, SELISIH, STATUS)
                    VALUES (@No, 'admin', CURRENT_DATE, CURRENT_DATE, CURRENT_TIME, CURRENT_TIME, 100000, 100000, 0, 0, 0)
                    """, new { No = shiftNo });

                await conn.ExecuteAsync("""
                    INSERT INTO TRANS_JUAL (
                        NOTRANS, TGL_TRANS, JAM_TRANS, KODE_PELANGGAN, NAMA_PELANGGAN, KODE, CARA_BAYAR,
                        TOTAL_TRANS, TOTAL_KREDIT, JML_BAYAR, DIBAYAR, NILAI_KARTU, KODE_BANK, JNS_KARTU,
                        ADMIN_KARTU_PERSEN, ADMIN_KARTU_NILAI, STATUS_TERBAYAR, KODE_SETORAN, TOTALHRGBELI
                    ) VALUES (
                        @No, CURRENT_DATE, CURRENT_TIME, 'Tunai', 'Tunai', 'TS', 'Tunai',
                        32300, 0, 32300, 0, 32300, 'QRIS', 'Debet',
                        0.7, 300, 1, @Shift, 20000
                    )
                    """, new { No = saleNo, Shift = shiftNo });
            }

            // Receipt payload reports CardBreakdown & IsBankSettled = false
            var payload = await _fx.Client.GetFromJsonAsync<JsonElement>($"/api/cash/deposits/{shiftNo}/receipt-payload");
            var sum = payload.GetProperty("data").GetProperty("summary");
            Assert.Equal(32300m, sum.GetProperty("totalQris").GetDecimal());
            Assert.Equal(300m, sum.GetProperty("totalAdminKartu").GetDecimal());
            Assert.False(sum.GetProperty("isBankSettled").GetBoolean());

            // Post settlement atomically (MDR actual = 226)
            var post = await _fx.Client.PostAsJsonAsync($"/api/cash/deposits/{shiftNo}/settle-bank", new
            {
                mdrBank = 226m,
                bankGroup = "Bank",
                catatan = "Test settlement QRIS"
            });
            post.EnsureSuccessStatusCode();
            var postJson = await post.Content.ReadFromJsonAsync<JsonElement>();
            var postData = postJson.GetProperty("data");
            Assert.Equal(32300m, postData.GetProperty("bruto").GetDecimal());
            Assert.Equal(32000m, postData.GetProperty("pokok").GetDecimal());
            Assert.Equal(300m, postData.GetProperty("adminDitagih").GetDecimal());
            Assert.Equal(226m, postData.GetProperty("mdrBank").GetDecimal());
            Assert.Equal(32074m, postData.GetProperty("netoMasukBank").GetDecimal());
            Assert.Equal(74m, postData.GetProperty("surplusAdmin").GetDecimal());
            Assert.Equal(3, postData.GetProperty("entriesCreated").GetInt32());

            // Verify 3 PETTY_CASH rows in DB
            await using (var conn = new FbConnection(fb.BuildConnectionString()))
            {
                await conn.OpenAsync();
                var entries = (await conn.QueryAsync<dynamic>("""
                    SELECT TRIM(JENIS_BIAYA) AS JB, TRIM(COALESCE(JENISNERACA, '')) AS JN,
                           COALESCE(KAS_MASUK, 0) AS MASUK, COALESCE(KAS_KELUAR, 0) AS KELUAR
                    FROM PETTY_CASH
                    WHERE UPPER(TRIM(NOINVOICE)) = @No
                    ORDER BY TID
                    """, new { No = shiftNo })).ToList();
                Assert.Equal(3, entries.Count);
                Assert.Equal("", Convert.ToString(entries[0].JN));
                Assert.Equal(32000m, Convert.ToDecimal(entries[0].MASUK));
                Assert.Equal("PENDAPATAN NON OPERASIONAL", Convert.ToString(entries[1].JN));
                Assert.Equal(300m, Convert.ToDecimal(entries[1].MASUK));
                Assert.Equal("BIAYA UMUM DAN ADMINISTRASI", Convert.ToString(entries[2].JN));
                Assert.Equal(226m, Convert.ToDecimal(entries[2].KELUAR));
            }

            // Duplicate posting MUST return 409 Conflict
            var dup = await _fx.Client.PostAsJsonAsync($"/api/cash/deposits/{shiftNo}/settle-bank", new
            {
                mdrBank = 226m,
                bankGroup = "Bank"
            });
            Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);

            // Receipt payload now reports IsBankSettled = true
            var payloadAfter = await _fx.Client.GetFromJsonAsync<JsonElement>($"/api/cash/deposits/{shiftNo}/receipt-payload");
            Assert.True(payloadAfter.GetProperty("data").GetProperty("summary").GetProperty("isBankSettled").GetBoolean());
        }
        finally
        {
            await using var conn = new FbConnection(fb.BuildConnectionString());
            await conn.OpenAsync();
            await conn.ExecuteAsync("DELETE FROM PETTY_CASH WHERE UPPER(TRIM(NOINVOICE)) = @No", new { No = shiftNo });
            using (var tx = conn.BeginTransaction())
            {
                await KasirApiService.Core.Services.PettyCashLedgerHelper.RecalculateGroupBalanceAsync(conn, tx, "Bank");
                tx.Commit();
            }
            await conn.ExecuteAsync("DELETE FROM TRANS_JUAL WHERE TRIM(NOTRANS) = @No", new { No = saleNo });
            await conn.ExecuteAsync("DELETE FROM SETORAN_KASIR WHERE TRIM(NOTRANS) = @No", new { No = shiftNo });
        }
    }
}

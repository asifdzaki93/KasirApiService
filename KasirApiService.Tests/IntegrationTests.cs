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

        var sourceDb = @"c:\Program Files (x86)\Software Kasir\_data\DATA.FDB";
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

        const string testCode = "TEST-API-001";
        (await _fx.Client.PostAsJsonAsync("/api/master/items", new
        {
            kodeBarang = testCode,
            namaBarang = "Produk Uji API",
            barcode = "899999900001",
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

        // 4. Open & Close Shift
        var openResp = await (await _fx.Client.PostAsJsonAsync("/api/cash/shifts/open", new { saldoAwal = 100000m })).Content.ReadFromJsonAsync<JsonElement>();
        long shiftTid = openResp.GetProperty("data").GetProperty("tid").GetInt64();
        (await _fx.Client.PostAsJsonAsync($"/api/cash/shifts/{shiftTid}/close", new { tunaiAktual = 60000m })).EnsureSuccessStatusCode();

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

        var page1 = await (await _fx.Client.GetAsync("/api/master/items?q=TEST-PG-&page=1&limit=2&stockStatus=low&sortBy=kode&sortDir=asc")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(page1.GetProperty("success").GetBoolean());
        Assert.Equal(2, page1.GetProperty("data").GetArrayLength());
        var meta1 = page1.GetProperty("meta");
        Assert.Equal(4, meta1.GetProperty("total").GetInt32());
        Assert.Equal(2, meta1.GetProperty("totalPages").GetInt32());
        Assert.True(meta1.GetProperty("hasMore").GetBoolean());

        var page2 = await (await _fx.Client.GetAsync("/api/master/items?q=TEST-PG-&page=2&limit=2&stockStatus=low&sortBy=kode&sortDir=asc")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, page2.GetProperty("data").GetArrayLength());
        Assert.False(page2.GetProperty("meta").GetProperty("hasMore").GetBoolean());
    }
}

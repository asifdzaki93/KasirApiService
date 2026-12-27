using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Host.Security;
using KasirApiService.Host.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KasirApiService.Host.Controllers;

public sealed record AiAnalystChatRequest(
    string Message,
    bool IncludeWebSearch = false,
    DateTime? From = null,
    DateTime? To = null);

public sealed record AiAnalystChatResponse(
    string Answer,
    string Model,
    bool UsedStoreContext,
    bool UsedWebSearch,
    List<string> Sources);

public sealed record ReceiptParsedItemDto(
    string RawName,
    string? Barcode,
    decimal Qty,
    string Unit,
    decimal UnitPrice,
    decimal DiscountRp,
    decimal Subtotal,
    string? MatchedKodeBarang,
    string? MatchedNamaBarang,
    decimal? CurrentHrgBeli,
    decimal? CurrentHrgJual,
    bool IsNewItem);

public sealed record ReceiptParseResponse(
    string? SupplierName,
    string? InvoiceNumber,
    string? InvoiceDate,
    decimal GrandTotal,
    decimal DiscountTotal,
    string RawJson,
    List<ReceiptParsedItemDto> Items);

[ApiController]
[Route("api")]
public sealed class AiController : ControllerBase
{
    private readonly AiConfigService _aiConfig;
    private readonly IFirebirdDbFactory _db;
    private readonly IHttpClientFactory _httpFactory;

    public AiController(AiConfigService aiConfig, IFirebirdDbFactory db, IHttpClientFactory httpFactory)
    {
        _aiConfig = aiConfig;
        _db = db;
        _httpFactory = httpFactory;
    }

    [HttpGet("admin/ai-config")]
    [RequireMenu("MN0147")]
    public IActionResult GetConfig() =>
        Ok(ApiResponse<AiConfigMaskedResponse>.Ok(_aiConfig.GetMasked()));

    [HttpPut("admin/ai-config")]
    [RequireMenu("MN0147")]
    public IActionResult UpdateConfig([FromBody] UpdateAiConfigRequest req) =>
        Ok(ApiResponse<AiConfigMaskedResponse>.Ok(_aiConfig.Update(req)));

    [HttpGet("ai/status")]
    [Authorize]
    public IActionResult GetStatus() =>
        Ok(ApiResponse<AiStatusResponse>.Ok(_aiConfig.GetStatus()));

    [HttpPost("ai/analyst/chat")]
    [Authorize]
    public async Task<IActionResult> AnalystChat([FromBody] AiAnalystChatRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Message))
            return BadRequest(ApiResponse<object>.Fail("Pertanyaan tidak boleh kosong."));

        var (cfg, sumopodKey, tavilyKey) = _aiConfig.GetDecryptedForServer();
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(sumopodKey))
            return BadRequest(ApiResponse<object>.Fail("Fitur AI belum diaktifkan atau API Key Sumopod belum dikonfigurasi oleh Admin."));

        var from = (req.From ?? DateTime.Today.AddDays(-30)).Date;
        var to = (req.To ?? DateTime.Today).Date;
        var sources = new List<string>();
        string storeContext;

        await using (var conn = _db.CreateConnection())
        {
            await conn.OpenAsync(ct);
            var salesSum = await conn.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT COUNT(*) AS CNT, COALESCE(SUM(GRANDTOTAL), 0) AS OMZET FROM TRANS_JUAL WHERE CAST(TGL_TRANS AS DATE) BETWEEN @From AND @To",
                new { From = from, To = to });
            var lowStock = (await conn.QueryAsync<dynamic>(
                "SELECT FIRST 15 TRIM(KODE_BARANG) AS KODE, TRIM(NAMA_BARANG) AS NAMA, COALESCE(STOK_AKHIR, 0) AS STOK, COALESCE(STOK_MIN, 0) AS MIN_STOK FROM BARANG WHERE COALESCE(AKTIF,1)=1 AND COALESCE(STOK_MIN,0)>0 AND COALESCE(STOK_AKHIR,0)<=COALESCE(STOK_MIN,0) ORDER BY (COALESCE(STOK_MIN,0)-COALESCE(STOK_AKHIR,0)) DESC")).ToList();
            var topItems = (await conn.QueryAsync<dynamic>(
                "SELECT FIRST 10 TRIM(d.KODE_BARANG) AS KODE, TRIM(COALESCE(b.NAMA_BARANG, d.KODE_BARANG)) AS NAMA, SUM(COALESCE(d.QTY_JUAL, d.JML, 0)) AS QTY, SUM(COALESCE(d.SUBTOTAL, 0)) AS OMZET FROM TRANS_JUAL_DETIL d JOIN TRANS_JUAL h ON h.NOTRANS = d.NOTRANS LEFT JOIN BARANG b ON b.KODE_BARANG = d.KODE_BARANG WHERE CAST(h.TGL_TRANS AS DATE) BETWEEN @From AND @To GROUP BY d.KODE_BARANG, b.NAMA_BARANG ORDER BY SUM(COALESCE(d.SUBTOTAL, 0)) DESC",
                new { From = from, To = to })).ToList();

            storeContext = JsonSerializer.Serialize(new
            {
                periode = $"{from:yyyy-MM-dd} s/d {to:yyyy-MM-dd}",
                ringkasanPenjualan = new { jumlahTransaksi = Convert.ToInt32(salesSum?.CNT ?? 0), totalOmzet = Convert.ToDecimal(salesSum?.OMZET ?? 0m) },
                stokKritisTop15 = lowStock.Select(x => new { kode = $"{x.KODE}", nama = $"{x.NAMA}", stok = Convert.ToDecimal(x.STOK ?? 0m), min = Convert.ToDecimal(x.MIN_STOK ?? 0m) }),
                produkTerlarisTop10 = topItems.Select(x => new { kode = $"{x.KODE}", nama = $"{x.NAMA}", qty = Convert.ToDecimal(x.QTY ?? 0m), omzet = Convert.ToDecimal(x.OMZET ?? 0m) })
            });
            sources.Add("Data Toko Live (Firebird)");
        }

        string webContext = string.Empty;
        bool usedWeb = false;
        if (req.IncludeWebSearch && !string.IsNullOrWhiteSpace(tavilyKey))
        {
            try
            {
                var client = _httpFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(15);
                var tvBody = JsonSerializer.Serialize(new { api_key = tavilyKey, query = req.Message, max_results = 4, search_depth = "basic" });
                using var tvResp = await client.PostAsync("https://api.tavily.com/search", new StringContent(tvBody, Encoding.UTF8, "application/json"), ct);
                if (tvResp.IsSuccessStatusCode)
                {
                    webContext = await tvResp.Content.ReadAsStringAsync(ct);
                    usedWeb = true;
                    sources.Add("Tavily Web Search");
                }
            }
            catch
            {
                // Web search bersifat opsional, jangan gagalkan chat jika gagal.
            }
        }

        var systemPrompt = """
            Anda adalah asisten analis data retail SIMPOS BackOffice berbahasa Indonesia.
            Gunakan HANYA angka dari konteks data toko live yang diberikan; jangan pernah mengarang angka.
            Sajikan jawaban ringkas, terstruktur (bullet/tabel markdown), dan akhiri dengan rekomendasi tindakan nyata bila relevan.
            """;

        var userContent = $"Konteks Data Toko:\n{storeContext}\n" +
            (usedWeb ? $"\nKonteks Web:\n{webContext}\n" : string.Empty) +
            $"\nPertanyaan:\n{req.Message}";

        var payload = new
        {
            model = cfg.SumopodModel,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userContent }
            }
        };

        var llmClient = _httpFactory.CreateClient();
        llmClient.Timeout = TimeSpan.FromSeconds(60);
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{cfg.SumopodBaseUrl.TrimEnd('/')}/v1/chat/completions");
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sumopodKey);
        httpReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var llmResp = await llmClient.SendAsync(httpReq, ct);
        var rawResp = await llmResp.Content.ReadAsStringAsync(ct);
        if (!llmResp.IsSuccessStatusCode)
            return StatusCode((int)llmResp.StatusCode, ApiResponse<object>.Fail($"Sumopod API error ({(int)llmResp.StatusCode}): {rawResp}"));

        using var doc = JsonDocument.Parse(rawResp);
        var answer = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;
        return Ok(ApiResponse<AiAnalystChatResponse>.Ok(new AiAnalystChatResponse(answer, cfg.SumopodModel, true, usedWeb, sources)));
    }

    [HttpPost("ai/receipt/parse")]
    [Authorize]
    [RequestSizeLimit(25 * 1024 * 1024)]
    public async Task<IActionResult> ParseReceipt([FromForm] List<IFormFile> files, CancellationToken ct)
    {
        if (files is null || files.Count == 0)
            return BadRequest(ApiResponse<object>.Fail("Pilih minimal 1 gambar nota pembelian."));
        if (files.Count > 5)
            return BadRequest(ApiResponse<object>.Fail("Maksimal 5 halaman nota per permintaan."));

        var (cfg, sumopodKey, _) = _aiConfig.GetDecryptedForServer();
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(sumopodKey))
            return BadRequest(ApiResponse<object>.Fail("Fitur AI belum diaktifkan atau API Key Sumopod belum dikonfigurasi oleh Admin."));

        var contentParts = new List<object>
        {
            new
            {
                type = "text",
                text = """
                    Ekstrak isi nota/faktur pembelian retail Indonesia ini menjadi JSON murni tanpa markdown code fence:
                    {"supplierName":"","invoiceNumber":"","invoiceDate":"YYYY-MM-DD","discountTotal":0,"grandTotal":0,"items":[{"rawName":"","barcode":"","qty":1,"unit":"PCS","unitPrice":0,"discountRp":0,"subtotal":0}]}
                    Semua angka wajib numeric (bukan string berformat Rp). Gabungkan semua halaman bila lebih dari 1 foto.
                    """
            }
        };

        foreach (var file in files)
        {
            await using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            var mime = string.IsNullOrWhiteSpace(file.ContentType) ? "image/jpeg" : file.ContentType;
            contentParts.Add(new
            {
                type = "image_url",
                image_url = new { url = $"data:{mime};base64,{Convert.ToBase64String(ms.ToArray())}" }
            });
        }

        var payload = new
        {
            model = string.IsNullOrWhiteSpace(cfg.SumopodVisionModel) ? cfg.SumopodModel : cfg.SumopodVisionModel,
            temperature = 0.0,
            messages = new object[]
            {
                new { role = "user", content = contentParts }
            }
        };

        var llmClient = _httpFactory.CreateClient();
        llmClient.Timeout = TimeSpan.FromSeconds(90);
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{cfg.SumopodBaseUrl.TrimEnd('/')}/v1/chat/completions");
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sumopodKey);
        httpReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var llmResp = await llmClient.SendAsync(httpReq, ct);
        var rawResp = await llmResp.Content.ReadAsStringAsync(ct);
        if (!llmResp.IsSuccessStatusCode)
            return StatusCode((int)llmResp.StatusCode, ApiResponse<object>.Fail($"Sumopod Vision error ({(int)llmResp.StatusCode}): {rawResp}"));

        using var outer = JsonDocument.Parse(rawResp);
        var text = outer.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
        var cleaned = text.Trim();
        if (cleaned.StartsWith("```"))
        {
            var firstNl = cleaned.IndexOf('\n');
            if (firstNl > 0) cleaned = cleaned[(firstNl + 1)..];
            if (cleaned.EndsWith("```")) cleaned = cleaned[..^3];
            cleaned = cleaned.Trim();
        }

        var parsedItems = new List<ReceiptParsedItemDto>();
        string? sup = null, invNo = null, invDate = null;
        decimal grandTotal = 0m, discTotal = 0m;

        using var doc = JsonDocument.Parse(cleaned);
        var root = doc.RootElement;
        sup = GetStr(root, "supplierName");
        invNo = GetStr(root, "invoiceNumber");
        invDate = GetStr(root, "invoiceDate");
        grandTotal = GetDec(root, "grandTotal");
        discTotal = GetDec(root, "discountTotal");

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);
        var catalog = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_BARANG) AS KODE, TRIM(COALESCE(BARCODE,'')) AS BC1, TRIM(COALESCE(BARCODE2,'')) AS BC2, TRIM(COALESCE(NAMA_BARANG,'')) AS NAMA, COALESCE(HRG_BELI,0) AS HB, COALESCE(HRG_JUAL,0) AS HJ FROM BARANG WHERE COALESCE(AKTIF,1)=1")).ToList();

        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in itemsEl.EnumerateArray())
            {
                var rawName = GetStr(it, "rawName") ?? "";
                var bc = GetStr(it, "barcode");
                var qty = GetDec(it, "qty"); if (qty <= 0) qty = 1;
                var unit = GetStr(it, "unit") ?? "PCS";
                var price = GetDec(it, "unitPrice");
                var disc = GetDec(it, "discountRp");
                var sub = GetDec(it, "subtotal"); if (sub <= 0) sub = Math.Max(0, qty * price - disc);

                dynamic? hit = null;
                if (!string.IsNullOrWhiteSpace(bc))
                    hit = catalog.FirstOrDefault(c =>
                        string.Equals($"{c.BC1}", bc, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals($"{c.BC2}", bc, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals($"{c.KODE}", bc, StringComparison.OrdinalIgnoreCase));
                if (hit is null && rawName.Length >= 3)
                    hit = catalog.FirstOrDefault(c =>
                        string.Equals($"{c.NAMA}", rawName, StringComparison.OrdinalIgnoreCase) ||
                        $"{c.NAMA}".Contains(rawName, StringComparison.OrdinalIgnoreCase));

                parsedItems.Add(new ReceiptParsedItemDto(
                    rawName, bc, qty, unit, price, disc, sub,
                    hit is null ? null : $"{hit.KODE}",
                    hit is null ? null : $"{hit.NAMA}",
                    hit is null ? null : Convert.ToDecimal(hit.HB ?? 0m),
                    hit is null ? null : Convert.ToDecimal(hit.HJ ?? 0m),
                    hit is null));
            }
        }

        return Ok(ApiResponse<ReceiptParseResponse>.Ok(new ReceiptParseResponse(sup, invNo, invDate, grandTotal, discTotal, cleaned, parsedItems)));
    }

    private static string? GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal GetDec(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0m;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ds)) return ds;
        return 0m;
    }
}


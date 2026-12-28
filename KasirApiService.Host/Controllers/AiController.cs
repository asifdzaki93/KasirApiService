using System.Net.Http.Headers;
using System.Security.Claims;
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

public sealed record ReceiptItemCandidateDto(
    string KodeBarang,
    string NamaBarang,
    string Satuan,
    decimal HrgBeli,
    decimal HrgJual,
    int Score);

public sealed record ReceiptSupplierCandidateDto(
    string KodePemasok,
    string NamaPemasok,
    int Score);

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
    bool IsNewItem,
    decimal DiscPercent = 0m,
    string MatchStatus = "new",
    int MatchScore = 0,
    List<ReceiptItemCandidateDto>? Candidates = null);

public sealed record ReceiptParseResponse(
    string? SupplierName,
    string? InvoiceNumber,
    string? InvoiceDate,
    decimal GrandTotal,
    decimal DiscountTotal,
    string RawJson,
    List<ReceiptParsedItemDto> Items,
    string? SupplierAddress = null,
    string? SupplierPhone = null,
    string? MatchedKodePemasok = null,
    string? MatchedNamaPemasok = null,
    bool IsNewSupplier = false,
    int SupplierMatchScore = 0,
    List<ReceiptSupplierCandidateDto>? SupplierCandidates = null,
    string? CaraBayar = null,
    decimal BiayaLain = 0m,
    decimal Bayar = 0m,
    string? JatuhTempo = null);

public sealed record EnsureReceiptNewItemRequest(
    string TempId,
    string NamaBarang,
    string? Barcode,
    string? Satuan,
    decimal HrgBeli,
    decimal? HrgJual);

public sealed record EnsureReceiptMastersRequest(
    bool CreateSupplier,
    string? SupplierName,
    string? SupplierAddress,
    string? SupplierPhone,
    string? ExistingKodePemasok,
    List<EnsureReceiptNewItemRequest> NewItems);

public sealed record EnsureReceiptCreatedItemDto(
    string TempId,
    string KodeBarang,
    string NamaBarang,
    decimal HrgBeli,
    decimal HrgJual,
    string Satuan);

public sealed record EnsureReceiptMastersResponse(
    string? KodePemasok,
    string? NamaPemasok,
    bool SupplierCreated,
    List<EnsureReceiptCreatedItemDto> CreatedItems);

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
                    {"supplierName":"","supplierAddress":"","supplierPhone":"","invoiceNumber":"","invoiceDate":"YYYY-MM-DD","caraBayar":"Tunai","jatuhTempo":"","discountTotal":0,"biayaLain":0,"bayar":0,"grandTotal":0,"items":[{"rawName":"","barcode":"","qty":1,"unit":"PCS","unitPrice":0,"discPercent":0,"discountRp":0,"subtotal":0}]}
                    Aturan:
                    - caraBayar hanya "Tunai", "Kredit", atau "Transfer" (jika tertulis tempo/hutang/belum lunas pilih "Kredit").
                    - Semua angka wajib numeric (bukan string berformat Rp).
                    - Gabungkan semua halaman bila lebih dari 1 foto.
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
        using var doc = JsonDocument.Parse(cleaned);
        var root = doc.RootElement;
        var sup = GetStr(root, "supplierName");
        var supAddr = GetStr(root, "supplierAddress");
        var supPhone = GetStr(root, "supplierPhone");
        var invNo = GetStr(root, "invoiceNumber");
        var invDate = GetStr(root, "invoiceDate");
        var caraBayar = GetStr(root, "caraBayar");
        var jatuhTempo = GetStr(root, "jatuhTempo");
        var grandTotal = GetDec(root, "grandTotal");
        var discTotal = GetDec(root, "discountTotal");
        var biayaLain = GetDec(root, "biayaLain");
        var bayar = GetDec(root, "bayar");

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync(ct);

        var catalog = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_BARANG) AS KODE, TRIM(COALESCE(BARCODE,'')) AS BC1, TRIM(COALESCE(BARCODE2,'')) AS BC2, TRIM(COALESCE(NAMA_BARANG,'')) AS NAMA, TRIM(COALESCE(SATUAN,'PCS')) AS SAT, COALESCE(HRG_BELI,0) AS HB, COALESCE(HRG_JUAL,0) AS HJ FROM BARANG WHERE COALESCE(AKTIF,1)=1"))
            .Select(c => new KasirApiService.Core.Services.MatcherItemEntry(
                Convert.ToString(c.KODE) ?? "",
                Convert.ToString(c.BC1) ?? "",
                Convert.ToString(c.BC2) ?? "",
                Convert.ToString(c.NAMA) ?? "",
                Convert.ToString(c.SAT) ?? "PCS",
                Convert.ToDecimal(c.HB ?? 0m),
                Convert.ToDecimal(c.HJ ?? 0m)))
            .ToList();

        var suppliers = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_PEMASOK) AS KODE, TRIM(COALESCE(NAMA_PEMASOK,'')) AS NAMA FROM PEMASOK WHERE COALESCE(AKTIF,1)=1"))
            .Select(s => new KasirApiService.Core.Services.MatcherSupplierEntry(
                Convert.ToString(s.KODE) ?? "",
                Convert.ToString(s.NAMA) ?? ""))
            .ToList();

        // Stage 1: Fast local fuzzy matching for supplier
        var supCands = KasirApiService.Core.Services.ReceiptMatcherService.FindTopSupplierCandidates(sup, suppliers, 5);
        var topSup = supCands.FirstOrDefault();
        var supStatus = topSup is null ? "new" : KasirApiService.Core.Services.ReceiptMatcherService.ClassifyMatch(topSup.Score);
        string? matchedSupKode = topSup is not null && supStatus != "new" ? topSup.Entry.KodePemasok : null;
        string? matchedSupNama = topSup is not null && supStatus != "new" ? topSup.Entry.NamaPemasok : null;
        int supScore = topSup?.Score ?? 0;

        // Stage 1: Fast local fuzzy matching for items
        var staged = new List<(string RawName, string? Bc, decimal Qty, string Unit, decimal Price, decimal DiscPct, decimal DiscRp, decimal Sub, List<KasirApiService.Core.Services.MatcherCandidateResult<KasirApiService.Core.Services.MatcherItemEntry>> Cands, string Status, KasirApiService.Core.Services.MatcherItemEntry? Picked, int Score)>();
        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in itemsEl.EnumerateArray())
            {
                var rawName = GetStr(it, "rawName") ?? "";
                var bc = GetStr(it, "barcode");
                var qty = GetDec(it, "qty"); if (qty <= 0) qty = 1;
                var unit = GetStr(it, "unit") ?? "PCS";
                var price = GetDec(it, "unitPrice");
                var discPct = GetDec(it, "discPercent");
                var discRp = GetDec(it, "discountRp");
                if (discRp <= 0 && discPct > 0) discRp = Math.Round(qty * price * discPct / 100m, 0);
                if (discPct <= 0 && discRp > 0 && qty * price > 0) discPct = Math.Round(discRp / (qty * price) * 100m, 2);
                var sub = GetDec(it, "subtotal"); if (sub <= 0) sub = Math.Max(0, qty * price - discRp);

                var cands = KasirApiService.Core.Services.ReceiptMatcherService.FindTopItemCandidates(rawName, bc, catalog, 5);
                var top = cands.FirstOrDefault();
                var isBarcode = top?.Reason == "barcode";
                var status = top is null ? "new" : KasirApiService.Core.Services.ReceiptMatcherService.ClassifyMatch(top.Score, isBarcode);
                var picked = status == "new" ? null : top?.Entry;
                staged.Add((rawName, bc, qty, unit, price, discPct, discRp, sub, cands, status, picked, top?.Score ?? 0));
            }
        }

        // Stage 2: Single lightweight batch AI verification ONLY for ambiguous items / supplier
        var ambiguousItems = staged.Select((s, idx) => (s, idx)).Where(x => x.s.Status == "review" && x.s.Cands.Count > 0).ToList();
        if (ambiguousItems.Count > 0 || (supStatus == "review" && supCands.Count > 0))
        {
            try
            {
                var verifyObj = new
                {
                    supplier = supStatus == "review" ? new
                    {
                        raw = sup,
                        candidates = supCands.Select(c => new { code = c.Entry.KodePemasok, name = c.Entry.NamaPemasok })
                    } : null,
                    items = ambiguousItems.Select(x => new
                    {
                        idx = x.idx,
                        raw = x.s.RawName,
                        candidates = x.s.Cands.Select(c => new { code = c.Entry.KodeBarang, name = c.Entry.NamaBarang })
                    })
                };
                var vPayload = new
                {
                    model = cfg.SumopodModel,
                    temperature = 0.0,
                    messages = new object[]
                    {
                        new
                        {
                            role = "user",
                            content = "Cocokkan nama nota (raw) dengan kandidat database terbaik (pertimbangkan singkatan, typo, dan jangan cocokkan jika beda ukuran/varian). Jawab JSON murni tanpa markdown: {\"supplierCode\":null,\"items\":[{\"idx\":0,\"code\":null}]}. Gunakan null jika tidak ada yang cocok.\n" + JsonSerializer.Serialize(verifyObj)
                        }
                    }
                };
                using var vReq = new HttpRequestMessage(HttpMethod.Post, $"{cfg.SumopodBaseUrl.TrimEnd('/')}/v1/chat/completions");
                vReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sumopodKey);
                vReq.Content = new StringContent(JsonSerializer.Serialize(vPayload), Encoding.UTF8, "application/json");
                using var vResp = await llmClient.SendAsync(vReq, ct);
                if (vResp.IsSuccessStatusCode)
                {
                    var vRaw = await vResp.Content.ReadAsStringAsync(ct);
                    using var vOuter = JsonDocument.Parse(vRaw);
                    var vText = vOuter.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
                    vText = vText.Trim();
                    if (vText.StartsWith("```"))
                    {
                        var fn = vText.IndexOf('\n'); if (fn > 0) vText = vText[(fn + 1)..];
                        if (vText.EndsWith("```")) vText = vText[..^3];
                        vText = vText.Trim();
                    }
                    using var vDoc = JsonDocument.Parse(vText);
                    if (supStatus == "review" && vDoc.RootElement.TryGetProperty("supplierCode", out var scEl))
                    {
                        var chosenSup = scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                        var hitSup = chosenSup is null ? null : supCands.FirstOrDefault(c => string.Equals(c.Entry.KodePemasok, chosenSup, StringComparison.OrdinalIgnoreCase));
                        if (hitSup is not null)
                        {
                            matchedSupKode = hitSup.Entry.KodePemasok;
                            matchedSupNama = hitSup.Entry.NamaPemasok;
                            supStatus = "auto";
                        }
                        else
                        {
                            matchedSupKode = null;
                            matchedSupNama = null;
                            supStatus = "new";
                        }
                    }
                    if (vDoc.RootElement.TryGetProperty("items", out var vItems) && vItems.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var vi in vItems.EnumerateArray())
                        {
                            if (!vi.TryGetProperty("idx", out var idxEl) || !idxEl.TryGetInt32(out int idx) || idx < 0 || idx >= staged.Count) continue;
                            var chosenCode = vi.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
                            var st = staged[idx];
                            if (string.IsNullOrWhiteSpace(chosenCode))
                            {
                                staged[idx] = (st.RawName, st.Bc, st.Qty, st.Unit, st.Price, st.DiscPct, st.DiscRp, st.Sub, st.Cands, "new", null, st.Score);
                            }
                            else
                            {
                                var hit = st.Cands.FirstOrDefault(c => string.Equals(c.Entry.KodeBarang, chosenCode, StringComparison.OrdinalIgnoreCase));
                                if (hit is not null)
                                    staged[idx] = (st.RawName, st.Bc, st.Qty, st.Unit, st.Price, st.DiscPct, st.DiscRp, st.Sub, st.Cands, "review", hit.Entry, hit.Score);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Stage 2 is best-effort; fallback cleanly to Stage 1 candidates
            }
        }

        foreach (var s in staged)
        {
            var candDtos = s.Cands.Select(c => new ReceiptItemCandidateDto(
                c.Entry.KodeBarang, c.Entry.NamaBarang, c.Entry.Satuan, c.Entry.HrgBeli, c.Entry.HrgJual, c.Score)).ToList();
            parsedItems.Add(new ReceiptParsedItemDto(
                s.RawName, s.Bc, s.Qty, s.Unit, s.Price, s.DiscRp, s.Sub,
                s.Picked?.KodeBarang,
                s.Picked?.NamaBarang,
                s.Picked?.HrgBeli,
                s.Picked?.HrgJual,
                s.Picked is null,
                s.DiscPct,
                s.Status,
                s.Score,
                candDtos));
        }

        var supCandDtos = supCands.Select(c => new ReceiptSupplierCandidateDto(
            c.Entry.KodePemasok, c.Entry.NamaPemasok, c.Score)).ToList();

        return Ok(ApiResponse<ReceiptParseResponse>.Ok(new ReceiptParseResponse(
            sup, invNo, invDate, grandTotal, discTotal, cleaned, parsedItems,
            supAddr, supPhone, matchedSupKode, matchedSupNama, matchedSupKode is null && !string.IsNullOrWhiteSpace(sup),
            supScore, supCandDtos, caraBayar, biayaLain, bayar, jatuhTempo)));
    }

    [HttpPost("ai/receipt/ensure-masters")]
    [Authorize]
    public async Task<IActionResult> EnsureReceiptMasters([FromBody] EnsureReceiptMastersRequest req, CancellationToken ct)
    {
        try
        {
            var kdKar = User.FindFirstValue("kode_karyawan") ?? "admin";
            var result = await _db.ExecuteInTransactionAsync(async (conn, tx) =>
            {
                string? kodePem = req.ExistingKodePemasok?.Trim();
                string? namaPem = null;
                bool supCreated = false;

                if (req.CreateSupplier && !string.IsNullOrWhiteSpace(req.SupplierName) && string.IsNullOrWhiteSpace(kodePem))
                {
                    var nextPid = await conn.ExecuteScalarAsync<long>("SELECT COALESCE(MAX(PID), 0) + 1 FROM PEMASOK", transaction: tx);
                    kodePem = $"P{nextPid:D4}";
                    while (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)", new { K = kodePem }, tx) > 0)
                    {
                        nextPid++;
                        kodePem = $"P{nextPid:D4}";
                    }
                    namaPem = TrimLen(req.SupplierName, 100);
                    var alamat = TrimLen(req.SupplierAddress, 100);
                    var tlp = TrimLen(req.SupplierPhone, 15);

                    await conn.ExecuteAsync("""
                        INSERT INTO PEMASOK (PID, KODE_PEMASOK, NAMA_PEMASOK, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL, BATAS_KREDIT, AKTIF)
                        VALUES (NULL, @Kode, @Nama, @Alamat, '', @Tlp, '', '', 0, 1)
                        """, new { Kode = kodePem, Nama = namaPem, Alamat = alamat, Tlp = tlp }, tx);
                    await KasirApiService.Core.Services.UserLogService.WriteAsync(conn, tx, kdKar, kodePem, $"Auto-create Pemasok Scan Faktur: {namaPem}", "Insert");
                    supCreated = true;
                }
                else if (!string.IsNullOrWhiteSpace(kodePem))
                {
                    namaPem = await conn.ExecuteScalarAsync<string?>(
                        "SELECT FIRST 1 TRIM(NAMA_PEMASOK) FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)",
                        new { K = kodePem }, tx) ?? kodePem;
                }

                var createdItems = new List<EnsureReceiptCreatedItemDto>();
                var defaultSat = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_SATUAN) FROM SATUAN", transaction: tx) ?? "PCS";
                var defaultDiv = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_DIVISI) FROM DIVISI", transaction: tx) ?? string.Empty;
                var defaultKel = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_KELOMPOK) FROM KELOMPOK", transaction: tx) ?? string.Empty;
                var thnProd = DateTime.Today.Year.ToString();

                foreach (var it in req.NewItems ?? [])
                {
                    if (string.IsNullOrWhiteSpace(it.NamaBarang)) continue;

                    var nextBid = await conn.ExecuteScalarAsync<long>("SELECT COALESCE(MAX(BID), 0) + 1 FROM BARANG", transaction: tx);
                    var kdBrg = $"SF{nextBid:D6}";
                    while (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BARANG WHERE UPPER(TRIM(KODE_BARANG)) = UPPER(@K)", new { K = kdBrg }, tx) > 0)
                    {
                        nextBid++;
                        kdBrg = $"SF{nextBid:D6}";
                    }
                    var kdCari = kdBrg.Length >= 5 ? kdBrg[^5..] : kdBrg;

                    var nm = TrimLen(it.NamaBarang, 300);
                    var alias = TrimLen(nm, 30);
                    var satRaw = string.IsNullOrWhiteSpace(it.Satuan) ? defaultSat : it.Satuan.Trim().ToUpperInvariant();
                    var satExists = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SATUAN WHERE UPPER(TRIM(KODE_SATUAN)) = UPPER(@S)", new { S = satRaw }, tx) > 0;
                    var sat = satExists ? satRaw : defaultSat;
                    if (sat.Length > 10) sat = sat[..10];

                    var bc = TrimLen(it.Barcode, 50);
                    if (string.IsNullOrEmpty(bc)) bc = kdBrg;

                    var hb = Math.Max(0m, it.HrgBeli);
                    var hj = it.HrgJual.HasValue && it.HrgJual.Value > 0m ? it.HrgJual.Value : Math.Round(hb * 1.15m, 0);
                    var margin = hb > 0m && hj > 0m ? Math.Round((hj - hb) / hb * 100m, 2) : 0m;

                    await conn.ExecuteAsync("""
                        INSERT INTO BARANG (
                            BID, KODE_BARANG, KODE_CARI, BARCODE, BARCODE2, NAMA_BARANG, ALIAS,
                            SATUAN, DIVISI, KELOMPOK, PEMASOK, KODE_RAK, JENIS, THN_PRODUKSI, JML_REORDER,
                            HRG_BELI, MARGIN, HRG_JUAL, HPP,
                            STOK_MIN, STOK_MAKS, STOK_AWAL, STOK_MASUK, STOK_KELUAR, STOK_OPNAME, STOK_AKHIR,
                            KETERANGAN, CEKFISIK, DPT_VOUCHER, STPOIN, POIN, POIN_PENUKARAN, KOMISI,
                            KONSINYASI, STATUS_TRANS, AKTIF, TGLUPDATE, JAMUPDATE
                        ) VALUES (
                            NULL, @Kd, @Kc, @Bc, '', @Nm, @Alias,
                            @Sat, @Div, @Kel, @Pem, '', 'Barang', @Thn, 0,
                            @Hb, @Margin, @Hj, @Hb,
                            0, 0, 0, 0, 0, 0, 0,
                            'Auto-create Scan Faktur', 0, 0, 0, 0, 0, 0,
                            0, 0, 1, CURRENT_DATE, CURRENT_TIME
                        )
                        """, new
                    {
                        Kd = kdBrg,
                        Kc = kdCari,
                        Bc = bc,
                        Nm = nm,
                        Alias = alias,
                        Sat = sat,
                        Div = defaultDiv,
                        Kel = defaultKel,
                        Pem = kodePem ?? string.Empty,
                        Thn = thnProd,
                        Hb = hb,
                        Margin = margin,
                        Hj = hj
                    }, tx);
                    await KasirApiService.Core.Services.UserLogService.WriteAsync(conn, tx, kdKar, kdBrg, $"Auto-create Barang Scan Faktur: {nm}", "Insert");
                    createdItems.Add(new EnsureReceiptCreatedItemDto(it.TempId, kdBrg, nm, hb, hj, sat));
                }

                return new EnsureReceiptMastersResponse(kodePem, namaPem, supCreated, createdItems);
            });

            return Ok(ApiResponse<EnsureReceiptMastersResponse>.Ok(result));
        }
        catch (Exception ex)
        {
            return StatusCode(500, ApiResponse<object>.Fail($"Gagal membuat master pemasok/produk baru: {ex.Message}"));
        }
    }

    private static string TrimLen(string? s, int maxLen)
    {
        var t = (s ?? string.Empty).Trim();
        return t.Length > maxLen ? t[..maxLen] : t;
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


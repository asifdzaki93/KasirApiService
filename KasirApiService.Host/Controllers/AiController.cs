using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using KasirApiService.Host.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KasirApiService.Host.Controllers;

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

public sealed record ReceiptDivisionOptionDto(
    string KodeDivisi,
    string NamaDivisi);

public sealed record ReceiptGroupOptionDto(
    string KodeKelompok,
    string NamaKelompok,
    string KodeDivisi);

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
    List<ReceiptItemCandidateDto>? Candidates = null,
    string? MatchedKodeDivisi = null,
    string? MatchedKodeKelompok = null,
    string? MatchedNamaKelompok = null,
    string? SuggestedGroupName = null,
    bool IsNewGroup = false);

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
    string? JatuhTempo = null,
    List<ReceiptDivisionOptionDto>? AvailableDivisions = null,
    List<ReceiptGroupOptionDto>? AvailableGroups = null);

public sealed record EnsureReceiptNewItemRequest(
    string TempId,
    string NamaBarang,
    string? Barcode,
    string? Satuan,
    decimal HrgBeli,
    decimal? HrgJual,
    string? KodeDivisi = null,
    string? KodeKelompok = null,
    bool CreateGroup = false,
    string? NewGroupName = null,
    int Konsinyasi = 0);

public sealed record EnsureReceiptMastersRequest(
    bool CreateSupplier,
    string? SupplierName,
    string? SupplierAddress,
    string? SupplierPhone,
    string? ExistingKodePemasok,
    List<EnsureReceiptNewItemRequest> NewItems);

public sealed record EnsureReceiptCreatedGroupDto(
    string KodeKelompok,
    string NamaKelompok,
    string KodeDivisi);

public sealed record EnsureReceiptCreatedItemDto(
    string TempId,
    string KodeBarang,
    string NamaBarang,
    decimal HrgBeli,
    decimal HrgJual,
    string Satuan,
    string KodeDivisi = "",
    string KodeKelompok = "",
    string NamaKelompok = "");

public sealed record EnsureReceiptMastersResponse(
    string? KodePemasok,
    string? NamaPemasok,
    bool SupplierCreated,
    List<EnsureReceiptCreatedItemDto> CreatedItems,
    List<EnsureReceiptCreatedGroupDto>? CreatedGroups = null);

[ApiController]
[Route("api")]
public sealed class AiController : ControllerBase
{
    private readonly AiConfigService _aiConfig;
    private readonly AiAnalystOrchestratorService _orchestrator;
    private readonly MasterCatalogService _catalog;
    private readonly IFirebirdDbFactory _db;
    private readonly IHttpClientFactory _httpFactory;

    public AiController(
        AiConfigService aiConfig,
        AiAnalystOrchestratorService orchestrator,
        MasterCatalogService catalog,
        IFirebirdDbFactory db,
        IHttpClientFactory httpFactory)
    {
        _aiConfig = aiConfig;
        _orchestrator = orchestrator;
        _catalog = catalog;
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

        var response = await _orchestrator.AnalyzeAsync(req, ct);
        return Ok(ApiResponse<AiAnalystChatResponse>.Ok(response));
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
                    {"supplierName":"","supplierAddress":"","supplierPhone":"","invoiceNumber":"","invoiceDate":"YYYY-MM-DD","caraBayar":"Tunai","jatuhTempo":"","discountTotal":0,"biayaLain":0,"bayar":0,"grandTotal":0,"items":[{"rawName":"","barcode":"","categoryHint":"","qty":1,"unit":"PCS","unitPrice":0,"discPercent":0,"discountRp":0,"subtotal":0}]}
                    Aturan:
                    - caraBayar hanya "Tunai", "Kredit", atau "Transfer" (jika tertulis tempo/hutang/belum lunas pilih "Kredit").
                    - categoryHint isi kategori barang singkat berbahasa Indonesia (mis. "Furnitur", "ATK", "Minuman", "Snack", "Elektronik", "Sembako").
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
        var cleaned = StripFence(text);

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
            .Select(c => new MatcherItemEntry(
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
            .Select(s => new MatcherSupplierEntry(
                Convert.ToString(s.KODE) ?? "",
                Convert.ToString(s.NAMA) ?? ""))
            .ToList();

        var divisions = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_DIVISI) AS KODE, TRIM(COALESCE(NAMA_DIVISI, KODE_DIVISI)) AS NAMA FROM DIVISI ORDER BY NAMA_DIVISI"))
            .Select(d => new ReceiptDivisionOptionDto(Convert.ToString(d.KODE) ?? "", Convert.ToString(d.NAMA) ?? ""))
            .Where(d => !string.IsNullOrWhiteSpace(d.KodeDivisi))
            .ToList();

        var groups = (await conn.QueryAsync<dynamic>(
            "SELECT TRIM(KODE_KELOMPOK) AS KODE, TRIM(COALESCE(NAMA_KELOMPOK, KODE_KELOMPOK)) AS NAMA, TRIM(COALESCE(KODE_DIVISI, '')) AS DIVISI FROM KELOMPOK ORDER BY NAMA_KELOMPOK"))
            .Select(g => new ReceiptGroupOptionDto(Convert.ToString(g.KODE) ?? "", Convert.ToString(g.NAMA) ?? "", Convert.ToString(g.DIVISI) ?? ""))
            .Where(g => !string.IsNullOrWhiteSpace(g.KodeKelompok))
            .ToList();

        var defaultDivKode = divisions.FirstOrDefault()?.KodeDivisi ?? "01";

        // Stage 1: Fast local fuzzy matching for supplier
        var supCands = ReceiptMatcherService.FindTopSupplierCandidates(sup, suppliers, 5);
        var topSup = supCands.FirstOrDefault();
        var supStatus = topSup is null ? "new" : ReceiptMatcherService.ClassifyMatch(topSup.Score);
        string? matchedSupKode = topSup is not null && supStatus != "new" ? topSup.Entry.KodePemasok : null;
        string? matchedSupNama = topSup is not null && supStatus != "new" ? topSup.Entry.NamaPemasok : null;
        int supScore = topSup?.Score ?? 0;

        // Stage 1: Fast local fuzzy matching for items + kelompok
        var staged = new List<StagedReceiptItem>();
        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in itemsEl.EnumerateArray())
            {
                var rawName = GetStr(it, "rawName") ?? "";
                var bc = GetStr(it, "barcode");
                var catHint = GetStr(it, "categoryHint")?.Trim();
                var qty = GetDec(it, "qty"); if (qty <= 0) qty = 1;
                var unit = GetStr(it, "unit") ?? "PCS";
                var price = GetDec(it, "unitPrice");
                var discPct = GetDec(it, "discPercent");
                var discRp = GetDec(it, "discountRp");
                if (discRp <= 0 && discPct > 0) discRp = Math.Round(qty * price * discPct / 100m, 0);
                if (discPct <= 0 && discRp > 0 && qty * price > 0) discPct = Math.Round(discRp / (qty * price) * 100m, 2);
                var sub = GetDec(it, "subtotal"); if (sub <= 0) sub = Math.Max(0, qty * price - discRp);

                var cands = ReceiptMatcherService.FindTopItemCandidates(rawName, bc, catalog, 5);
                var top = cands.FirstOrDefault();
                var isBarcode = top?.Reason == "barcode";
                var status = top is null ? "new" : ReceiptMatcherService.ClassifyMatch(top.Score, isBarcode);
                var picked = status == "new" ? null : top?.Entry;

                var grpMatch = MatchGroupLocal(catHint, rawName, groups);
                staged.Add(new StagedReceiptItem(
                    rawName, bc, catHint, qty, unit, price, discPct, discRp, sub,
                    cands, status, picked, top?.Score ?? 0,
                    grpMatch?.KodeDivisi is { Length: > 0 } md ? md : defaultDivKode,
                    grpMatch?.KodeKelompok,
                    grpMatch?.NamaKelompok,
                    string.IsNullOrWhiteSpace(catHint) ? "Umum" : catHint,
                    grpMatch is null));
            }
        }

        // Stage 2: Single lightweight batch AI verification for ambiguous items/supplier AND group matching for new items
        var ambiguousItems = staged.Select((s, idx) => (s, idx)).Where(x => x.s.Status == "review" && x.s.Cands.Count > 0).ToList();
        var itemsNeedingGroup = staged.Select((s, idx) => (s, idx)).Where(x => x.s.Status != "auto" && groups.Count > 0).ToList();
        if (ambiguousItems.Count > 0 || (supStatus == "review" && supCands.Count > 0) || itemsNeedingGroup.Count > 0)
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
                    }),
                    existingDivisions = divisions.Take(30).Select(d => new { code = d.KodeDivisi, name = d.NamaDivisi }),
                    existingGroups = groups.Take(60).Select(g => new { code = g.KodeKelompok, name = g.NamaKelompok, divisionCode = g.KodeDivisi }),
                    classifyGroups = itemsNeedingGroup.Select(x => new { idx = x.idx, name = x.s.RawName, hint = x.s.CatHint })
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
                            content = "1) Cocokkan nama nota (items.raw) & supplier dengan kandidat database terbaik (null bila tidak ada yang cocok). 2) Untuk setiap entry classifyGroups, pilih existing groupCode bila sudah ada yang sesuai; jika belum ada yang sesuai isi groupCode=null, newGroupName=nama kelompok baru singkat (Bahasa Indonesia), dan divisionCode yang paling sesuai. Jawab JSON murni tanpa markdown: {\"supplierCode\":null,\"items\":[{\"idx\":0,\"code\":null}],\"groups\":[{\"idx\":0,\"groupCode\":null,\"newGroupName\":\"\",\"divisionCode\":\"\"}]}.\n" + JsonSerializer.Serialize(verifyObj)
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
                    var vText = StripFence(vOuter.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}");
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
                                staged[idx] = st with { Status = "new", Picked = null };
                            }
                            else
                            {
                                var hit = st.Cands.FirstOrDefault(c => string.Equals(c.Entry.KodeBarang, chosenCode, StringComparison.OrdinalIgnoreCase));
                                if (hit is not null)
                                    staged[idx] = st with { Status = "review", Picked = hit.Entry, Score = hit.Score };
                            }
                        }
                    }

                    if (vDoc.RootElement.TryGetProperty("groups", out var vGroups) && vGroups.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var vg in vGroups.EnumerateArray())
                        {
                            if (!vg.TryGetProperty("idx", out var idxEl) || !idxEl.TryGetInt32(out int idx) || idx < 0 || idx >= staged.Count) continue;
                            var st = staged[idx];
                            var gCode = GetStr(vg, "groupCode")?.Trim();
                            var newGrp = GetStr(vg, "newGroupName")?.Trim();
                            var dCode = GetStr(vg, "divisionCode")?.Trim();

                            var hitGrp = !string.IsNullOrWhiteSpace(gCode)
                                ? groups.FirstOrDefault(g => string.Equals(g.KodeKelompok, gCode, StringComparison.OrdinalIgnoreCase))
                                : null;
                            if (hitGrp is not null)
                            {
                                staged[idx] = st with
                                {
                                    MatchedDivKode = string.IsNullOrWhiteSpace(hitGrp.KodeDivisi) ? defaultDivKode : hitGrp.KodeDivisi,
                                    MatchedKelKode = hitGrp.KodeKelompok,
                                    MatchedKelNama = hitGrp.NamaKelompok,
                                    IsNewGroup = false
                                };
                            }
                            else if (!string.IsNullOrWhiteSpace(newGrp))
                            {
                                var validDiv = !string.IsNullOrWhiteSpace(dCode) && divisions.Any(d => string.Equals(d.KodeDivisi, dCode, StringComparison.OrdinalIgnoreCase))
                                    ? dCode
                                    : defaultDivKode;
                                staged[idx] = st with
                                {
                                    MatchedDivKode = validDiv,
                                    MatchedKelKode = null,
                                    MatchedKelNama = null,
                                    SuggestedGroupName = TrimLen(newGrp, 40),
                                    IsNewGroup = true
                                };
                            }
                        }
                    }
                }
            }
            catch
            {
                // Stage 2 best-effort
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
                candDtos,
                s.MatchedDivKode,
                s.MatchedKelKode,
                s.MatchedKelNama,
                s.SuggestedGroupName,
                s.IsNewGroup));
        }

        var supCandDtos = supCands.Select(c => new ReceiptSupplierCandidateDto(
            c.Entry.KodePemasok, c.Entry.NamaPemasok, c.Score)).ToList();

        return Ok(ApiResponse<ReceiptParseResponse>.Ok(new ReceiptParseResponse(
            sup, invNo, invDate, grandTotal, discTotal, cleaned, parsedItems,
            supAddr, supPhone, matchedSupKode, matchedSupNama, matchedSupKode is null && !string.IsNullOrWhiteSpace(sup),
            supScore, supCandDtos, caraBayar, biayaLain, bayar, jatuhTempo,
            divisions, groups)));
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
                    kodePem = await MasterCodeGenerator.ComputeNextSupplierCodeAsync(conn, tx);
                    namaPem = TrimLen(req.SupplierName, 100);
                    var alamat = TrimLen(req.SupplierAddress, 100);
                    var tlp = TrimLen(req.SupplierPhone, 15);

                    await conn.ExecuteAsync("""
                        INSERT INTO PEMASOK (PID, KODE_PEMASOK, NAMA_PEMASOK, ALAMAT, KOTA, NO_TLP, NO_HP, EMAIL, BATAS_KREDIT, AKTIF)
                        VALUES (NULL, @Kode, @Nama, @Alamat, '', @Tlp, '', '', 0, 1)
                        """, new { Kode = kodePem, Nama = namaPem, Alamat = alamat, Tlp = tlp }, tx);
                    await UserLogService.WriteAsync(conn, tx, kdKar, kodePem, $"Auto-create Pemasok Scan Faktur: {namaPem}", "Insert");
                    supCreated = true;
                }
                else if (!string.IsNullOrWhiteSpace(kodePem))
                {
                    namaPem = await conn.ExecuteScalarAsync<string?>(
                        "SELECT FIRST 1 TRIM(NAMA_PEMASOK) FROM PEMASOK WHERE UPPER(TRIM(KODE_PEMASOK)) = UPPER(@K)",
                        new { K = kodePem }, tx) ?? kodePem;
                }

                var createdGroups = new List<EnsureReceiptCreatedGroupDto>();
                var groupCacheByName = new Dictionary<string, (string Kode, string Nama, string Div)>(StringComparer.OrdinalIgnoreCase);

                var defaultSat = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_SATUAN) FROM SATUAN", transaction: tx) ?? "PCS";
                var defaultDiv = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_DIVISI) FROM DIVISI ORDER BY KODE_DIVISI", transaction: tx) ?? "01";
                var defaultKel = await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_KELOMPOK) FROM KELOMPOK WHERE TRIM(KODE_DIVISI) = @D ORDER BY KODE_KELOMPOK", new { D = defaultDiv }, tx)
                                 ?? await conn.ExecuteScalarAsync<string?>("SELECT FIRST 1 TRIM(KODE_KELOMPOK) FROM KELOMPOK ORDER BY KODE_KELOMPOK", transaction: tx)
                                 ?? "001";
                var thnProd = DateTime.Today.Year.ToString();

                var createdItems = new List<EnsureReceiptCreatedItemDto>();

                foreach (var it in req.NewItems ?? [])
                {
                    if (string.IsNullOrWhiteSpace(it.NamaBarang)) continue;

                    string divKode = string.IsNullOrWhiteSpace(it.KodeDivisi) ? defaultDiv : it.KodeDivisi.Trim();
                    string kelKode = it.KodeKelompok?.Trim() ?? string.Empty;
                    string kelNama = string.Empty;

                    // Buat / reuse kelompok baru bila diminta
                    if (it.CreateGroup && !string.IsNullOrWhiteSpace(it.NewGroupName))
                    {
                        var desiredName = TrimLen(it.NewGroupName, 50);
                        if (groupCacheByName.TryGetValue(desiredName, out var cached))
                        {
                            kelKode = cached.Kode;
                            kelNama = cached.Nama;
                            divKode = cached.Div;
                        }
                        else
                        {
                            var existingGrp = await conn.QueryFirstOrDefaultAsync<dynamic>(
                                "SELECT FIRST 1 TRIM(KODE_KELOMPOK) AS K, TRIM(NAMA_KELOMPOK) AS NM, TRIM(COALESCE(KODE_DIVISI,'')) AS D FROM KELOMPOK WHERE UPPER(TRIM(NAMA_KELOMPOK)) = UPPER(@Nm)",
                                new { Nm = desiredName }, tx);
                            if (existingGrp is not null)
                            {
                                kelKode = Convert.ToString(existingGrp.K) ?? defaultKel;
                                kelNama = Convert.ToString(existingGrp.NM) ?? desiredName;
                                var exDiv = Convert.ToString(existingGrp.D);
                                if (!string.IsNullOrWhiteSpace(exDiv)) divKode = exDiv;
                            }
                            else
                            {
                                kelKode = await MasterCodeGenerator.ComputeNextGroupCodeAsync(conn, tx);
                                kelNama = desiredName;
                                await conn.ExecuteAsync(
                                    "INSERT INTO KELOMPOK (KODE_KELOMPOK, NAMA_KELOMPOK, KODE_INDEX, KODE_DIVISI) VALUES (@K, @Nm, @K, @Div)",
                                    new { K = kelKode, Nm = kelNama, Div = divKode }, tx);
                                await UserLogService.WriteAsync(conn, tx, kdKar, kelKode, $"Auto-create Kelompok Scan Faktur: {kelNama}", "Insert");
                                createdGroups.Add(new EnsureReceiptCreatedGroupDto(kelKode, kelNama, divKode));
                            }
                            groupCacheByName[desiredName] = (kelKode, kelNama, divKode);
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(kelKode))
                    {
                        var grpInfo = await conn.QueryFirstOrDefaultAsync<dynamic>(
                            "SELECT FIRST 1 TRIM(NAMA_KELOMPOK) AS NM, TRIM(COALESCE(KODE_DIVISI,'')) AS D FROM KELOMPOK WHERE UPPER(TRIM(KODE_KELOMPOK)) = UPPER(@K)",
                            new { K = kelKode }, tx);
                        if (grpInfo is not null)
                        {
                            kelNama = Convert.ToString(grpInfo.NM) ?? kelKode;
                            var gDiv = Convert.ToString(grpInfo.D);
                            if (!string.IsNullOrWhiteSpace(gDiv) && string.IsNullOrWhiteSpace(it.KodeDivisi))
                                divKode = gDiv;
                        }
                    }
                    else
                    {
                        kelKode = defaultKel;
                        kelNama = await conn.ExecuteScalarAsync<string?>(
                            "SELECT FIRST 1 TRIM(NAMA_KELOMPOK) FROM KELOMPOK WHERE TRIM(KODE_KELOMPOK) = @K",
                            new { K = kelKode }, tx) ?? kelKode;
                    }

                    // Gunakan logika resmi Master Barang (DDKKKSSSSS)
                    var plu = await MasterCodeGenerator.ComputeNextPluAsync(conn, divKode, kelKode, tx);
                    var kdBrg = plu.KodeBarang;
                    var kdCari = plu.KodeCari;

                    var nm = TrimLen(it.NamaBarang, 300);
                    var alias = TrimLen(nm, 30);
                    var satRaw = string.IsNullOrWhiteSpace(it.Satuan) ? defaultSat : it.Satuan.Trim().ToUpperInvariant();
                    var satExists = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SATUAN WHERE UPPER(TRIM(KODE_SATUAN)) = UPPER(@S)", new { S = satRaw }, tx) > 0;
                    var sat = satExists ? satRaw : defaultSat;
                    if (sat.Length > 10) sat = sat[..10];

                    var bc = TrimLen(it.Barcode, 50);
                    if (string.IsNullOrEmpty(bc)) bc = string.IsNullOrEmpty(plu.Barcode) ? kdBrg : plu.Barcode;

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
                            @Konsi, 0, 1, CURRENT_DATE, CURRENT_TIME
                        )
                        """, new
                    {
                        Kd = kdBrg,
                        Kc = kdCari,
                        Bc = bc,
                        Nm = nm,
                        Alias = alias,
                        Sat = sat,
                        Div = plu.Divisi,
                        Kel = plu.Kelompok,
                        Pem = kodePem ?? string.Empty,
                        Thn = thnProd,
                        Hb = hb,
                        Margin = margin,
                        Hj = hj,
                        Konsi = it.Konsinyasi != 0 ? 1 : 0
                    }, tx);
                    await UserLogService.WriteAsync(conn, tx, kdKar, kdBrg, $"Auto-create Barang Scan Faktur: {nm} (Kelompok: {kelNama})", "Insert");
                    createdItems.Add(new EnsureReceiptCreatedItemDto(it.TempId, kdBrg, nm, hb, hj, sat, plu.Divisi, plu.Kelompok, kelNama));
                }

                return new EnsureReceiptMastersResponse(kodePem, namaPem, supCreated, createdItems, createdGroups);
            });

            _catalog.Invalidate();
            return Ok(ApiResponse<EnsureReceiptMastersResponse>.Ok(result));
        }
        catch (Exception ex)
        {
            return StatusCode(500, ApiResponse<object>.Fail($"Gagal membuat master pemasok/kelompok/produk baru: {ex.Message}"));
        }
    }

    private sealed record StagedReceiptItem(
        string RawName,
        string? Bc,
        string? CatHint,
        decimal Qty,
        string Unit,
        decimal Price,
        decimal DiscPct,
        decimal DiscRp,
        decimal Sub,
        List<MatcherCandidateResult<MatcherItemEntry>> Cands,
        string Status,
        MatcherItemEntry? Picked,
        int Score,
        string MatchedDivKode,
        string? MatchedKelKode,
        string? MatchedKelNama,
        string? SuggestedGroupName,
        bool IsNewGroup);

    private static ReceiptGroupOptionDto? MatchGroupLocal(
        string? categoryHint,
        string rawName,
        List<ReceiptGroupOptionDto> groups)
    {
        if (groups.Count == 0) return null;
        var probes = new[] { categoryHint, rawName }.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        ReceiptGroupOptionDto? best = null;
        int bestScore = 0;

        foreach (var probe in probes)
        {
            foreach (var g in groups)
            {
                int score = ReceiptMatcherService.ScoreName(probe!, g.NamaKelompok);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = g;
                }
            }
        }
        return bestScore >= 72 ? best : null;
    }

    private static string StripFence(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("```"))
        {
            var firstNl = s.IndexOf('\n');
            if (firstNl > 0) s = s[(firstNl + 1)..];
            if (s.EndsWith("```")) s = s[..^3];
            s = s.Trim();
        }
        return s;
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

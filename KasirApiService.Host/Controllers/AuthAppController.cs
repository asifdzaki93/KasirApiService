using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
using KasirApiService.Host.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api")]
public sealed class AuthAppController : ControllerBase
{
    private readonly AuthService _auth;
    private readonly JwtAuthService _jwt;
    private readonly IFirebirdDbFactory _db;

    public AuthAppController(AuthService auth, JwtAuthService jwt, IFirebirdDbFactory db)
    {
        _auth = auth;
        _jwt = jwt;
        _db = db;
    }

    [HttpPost("auth/login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequest req,
        [FromServices] ExtendedSettingsStore extStore)
    {
        var (ok, user, menus, error) = await _auth.LoginAsync(req.UsrId, req.Password);
        if (!ok || user is null)
            return Unauthorized(ApiResponse<object>.Fail(error ?? "Login gagal."));

        var token = _jwt.GenerateToken(user);
        return Ok(ApiResponse<object>.Ok(new
        {
            Token = token,
            User = new { user.UsrId, user.KodeKaryawan, user.NamaKaryawan, user.UsrLevel },
            Menus = menus.Where(m => m.Tampil == 1),
            AndroidOnlineEnabled = extStore.GetBool("aktifAndroidOnline", false)
        }));
    }

    [HttpGet("auth/me/menus")]
    [Authorize]
    public async Task<IActionResult> GetMyMenus()
    {
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        var level = User.FindFirstValue(ClaimTypes.Role) ?? "";
        var menus = await _auth.GetUserMenusAsync(usrId, level);
        return Ok(ApiResponse<object>.Ok(menus));
    }

    [HttpPost("auth/change-password")]
    [Authorize]
    public async Task<IActionResult> ChangeMyPassword([FromBody] SetApiPasswordRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length < 4)
            return BadRequest(ApiResponse<object>.Fail("Password minimal 4 karakter."));
        var usrId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        await _auth.SetApiPasswordAsync(usrId, req.NewPassword);
        return Ok(ApiResponse<object>.Ok(new { Message = "Password API berhasil diperbarui." }));
    }

    [HttpPost("auth/verify-supervisor")]
    [Authorize]
    public async Task<IActionResult> VerifySupervisor([FromBody] LoginRequest req)
    {
        var (ok, user, _, error) = await _auth.LoginAsync(req.UsrId, req.Password);
        if (!ok || user is null)
            return Unauthorized(ApiResponse<object>.Fail(error ?? "Kredensial supervisor tidak valid."));

        var lvl = user.UsrLevel?.Trim() ?? string.Empty;
        bool isPrivileged = lvl.Equals("Administrator", StringComparison.OrdinalIgnoreCase)
            || lvl.Equals("Supervisor", StringComparison.OrdinalIgnoreCase);
        if (!isPrivileged)
            return StatusCode(403, ApiResponse<object>.Fail("User bukan Administrator atau Supervisor."));

        var overrideToken = _jwt.GenerateSupervisorOverrideToken(user);
        return Ok(ApiResponse<object>.Ok(new
        {
            Authorized = true,
            Verified = true,
            SupervisorId = user.UsrId,
            UsrId = user.UsrId,
            SupervisorCode = user.KodeKaryawan,
            SupervisorName = user.NamaKaryawan,
            Nama = user.NamaKaryawan,
            Level = lvl,
            UsrLevel = lvl,
            OverrideToken = overrideToken,
            Message = "Otorisasi supervisor berhasil."
        }));
    }

    [HttpGet("app/health")]
    [AllowAnonymous]
    public async Task<IActionResult> Health(
        [FromServices] CloudflareTunnelService tunnel,
        [FromServices] ExtendedSettingsStore extStore)
    {
        var (connected, ver, err) = await _db.PingAsync();
        if (!connected)
            return StatusCode(503, ApiResponse<object>.Fail(
                $"Firebird disconnected: {err} | DB={_db.Settings.DatabaseLoc} | Host={_db.Settings.ComputerName}:{_db.Settings.Port} | SettingIni={_db.Settings.ResolvedSettingIniPath ?? "(tidak ditemukan)"} | Source={_db.Settings.DatabaseResolutionSource}"));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var serverDate = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM GETSERVERDATE");
        return Ok(ApiResponse<object>.Ok(new
        {
            Status = "Healthy",
            ApiVersion = typeof(AuthAppController).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
            TunnelEnabled = tunnel.IsEnabled,
            TunnelConnected = tunnel.IsConnected,
            TunnelStatus = tunnel.StatusText,
            PublicUrl = tunnel.PublicUrl,
            FirebirdVersion = ver,
            Database = _db.Settings.DatabaseLoc,
            ComputerName = _db.Settings.ComputerName,
            Port = _db.Settings.Port,
            SettingIniPath = _db.Settings.ResolvedSettingIniPath ?? string.Empty,
            InstallRoot = _db.Settings.ResolvedInstallRoot,
            DatabaseSource = _db.Settings.DatabaseResolutionSource,
            AndroidOnlineEnabled = extStore.GetBool("aktifAndroidOnline", false),
            ServerDate = serverDate
        }));
    }

    [HttpPost("app/check-update")]
    [Authorize]
    public async Task<IActionResult> CheckUpdate([FromServices] ApiSelfUpdaterService updater)
    {
        var msg = await updater.CheckAndApplyIfAvailableAsync();
        return Ok(ApiResponse<object>.Ok(new { updater.CurrentVersion, Status = msg }));
    }

    [HttpGet("app/settings")]
    [Authorize]
    public async Task<IActionResult> GetSettings(
        [FromServices] ExtendedSettingsStore extStore,
        [FromServices] ProductImageService productImages)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM SETING");
        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (seting is IDictionary<string, object> dict)
        {
            foreach (var (k, v) in dict)
                merged[k] = v is string s ? s.TrimEnd() : v;
        }
        foreach (var (k, v) in extStore.GetAll())
        {
            if (merged.ContainsKey(k)) continue;
            if (string.Equals(k, "productApiKey", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "googleCseApiKey", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "productApiBaseUrl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(k, "googleCseCx", StringComparison.OrdinalIgnoreCase))
                continue;
            merged[k] = v;
        }

        // Status efektif read-only Katalog Produk Global & Google CSE (dikelola tunggal di KasirApiService)
        var imgCfg = productImages.GetEffectiveConfig();
        merged["productApiBaseUrl"] = imgCfg.BaseUrl;
        merged["hasProductApiKey"] = imgCfg.HasProductApiKey ? "1" : "0";
        merged["productApiKey"] = imgCfg.HasProductApiKey ? "••••••••" : string.Empty;
        merged["hasGoogleCseApiKey"] = imgCfg.HasGoogleCseApiKey ? "1" : "0";
        merged["googleCseApiKey"] = imgCfg.HasGoogleCseApiKey ? "••••••••" : string.Empty;
        merged["googleCseCx"] = imgCfg.GoogleCseCx;
        merged["productApiConfigSource"] = imgCfg.OverallSource;

        // Default pembulatan biaya admin bank / QRIS (mengikuti pembulatan nota toko secara otomatis)
        if (!merged.ContainsKey("bulatkanAdminBank")) merged["bulatkanAdminBank"] = "1";
        if (!merged.ContainsKey("pembulatanAdminBank")) merged["pembulatanAdminBank"] = "0";
        if (!merged.ContainsKey("modePembulatanAdminBank")) merged["modePembulatanAdminBank"] = "AUTO";

        merged["_settingIniSynced"] = extStore.SettingIniSynced ? "1" : "0";
        merged["_settingIniPath"] = extStore.SettingIniPath ?? string.Empty;
        return Ok(ApiResponse<object>.Ok(merged));
    }

    [HttpGet("app/loyalty-settings")]
    [Authorize]
    public async Task<IActionResult> GetLoyaltySettings()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var r = await conn.QueryFirstOrDefaultAsync<dynamic>("""
            SELECT FIRST 1
                COALESCE(NILAI_POIN, 0) AS NILAI_POIN,
                COALESCE(MIN_BELI_VOUCHER, 0) AS MIN_BELI_VOUCHER,
                COALESCE(HADIAH_MEMBER, 0) AS HADIAH_MEMBER,
                COALESCE(POIN_DARI_TOTALJUAL, 0) AS POIN_DARI_TOTALJUAL,
                TRIM(COALESCE(OPERATOR, '>=')) AS OPERATOR,
                COALESCE(NOMINAL, 0) AS NOMINAL,
                COALESCE(POIN_BONUS, 0) AS POIN_BONUS,
                COALESCE(AKTIF_LEVEL, 0) AS AKTIF_LEVEL,
                COALESCE(HRGLEVELDGNPERSEN, 0) AS HRGLEVELDGNPERSEN,
                COALESCE(IJIN_USER_UPDATE_DISKON, 0) AS IJIN_USER_UPDATE_DISKON,
                COALESCE(AKTIF_PROMO, 0) AS AKTIF_PROMO,
                COALESCE(PROMOVCR_AKTIF, 0) AS PROMOVCR_AKTIF,
                COALESCE(PROMOVCR_MINTRANS, 0) AS PROMOVCR_MINTRANS,
                COALESCE(PROMOVCR_NOMINAL, 0) AS PROMOVCR_NOMINAL,
                COALESCE(PROMOVCR_MASA, 30) AS PROMOVCR_MASA
            FROM SETING
            """);
        if (r is null)
            return Ok(ApiResponse<LoyaltySettingsDto>.Ok(new LoyaltySettingsDto(0, 0, 0, 0, ">=", 0, 0, 0, 0, 0, 0, 0, 0, 0, 30)));

        return Ok(ApiResponse<LoyaltySettingsDto>.Ok(new LoyaltySettingsDto(
            NilaiPoin: Convert.ToDecimal(r.NILAI_POIN ?? 0m),
            MinBeliVoucher: Convert.ToDecimal(r.MIN_BELI_VOUCHER ?? 0m),
            HadiahMember: Convert.ToInt32(r.HADIAH_MEMBER ?? 0),
            PoinDariTotalJual: Convert.ToInt32(r.POIN_DARI_TOTALJUAL ?? 0),
            OperatorPoin: string.IsNullOrWhiteSpace(Convert.ToString(r.OPERATOR)) ? ">=" : Convert.ToString(r.OPERATOR)!.Trim(),
            NominalPoin: Convert.ToDecimal(r.NOMINAL ?? 0m),
            PoinBonus: Convert.ToInt32(r.POIN_BONUS ?? 0),
            AktifLevel: Convert.ToInt32(r.AKTIF_LEVEL ?? 0),
            HrgLevelDgnPersen: Convert.ToInt32(r.HRGLEVELDGNPERSEN ?? 0),
            IjinUserUpdateDiskon: Convert.ToInt32(r.IJIN_USER_UPDATE_DISKON ?? 0),
            AktifPromo: Convert.ToInt32(r.AKTIF_PROMO ?? 0),
            PromoVcrAktif: Convert.ToInt32(r.PROMOVCR_AKTIF ?? 0),
            PromoVcrMinTrans: Convert.ToDecimal(r.PROMOVCR_MINTRANS ?? 0m),
            PromoVcrNominal: Convert.ToDecimal(r.PROMOVCR_NOMINAL ?? 0m),
            PromoVcrMasa: Convert.ToInt32(r.PROMOVCR_MASA ?? 30))));
    }

    [HttpPut("app/loyalty-settings")]
    [Authorize]
    public async Task<IActionResult> UpdateLoyaltySettings([FromBody] LoyaltySettingsDto req)
    {
        var userId = User.Identity?.Name ?? "API";
        var op = string.IsNullOrWhiteSpace(req.OperatorPoin) ? ">=" : req.OperatorPoin.Trim();
        await _db.ExecuteInTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecuteAsync("""
                UPDATE SETING SET
                    NILAI_POIN = @NilaiPoin,
                    MIN_BELI_VOUCHER = @MinBeliVoucher,
                    HADIAH_MEMBER = @HadiahMember,
                    POIN_DARI_TOTALJUAL = @PoinDariTotalJual,
                    OPERATOR = @Op,
                    NOMINAL = @NominalPoin,
                    POIN_BONUS = @PoinBonus,
                    AKTIF_LEVEL = @AktifLevel,
                    HRGLEVELDGNPERSEN = @HrgLevelDgnPersen,
                    IJIN_USER_UPDATE_DISKON = @IjinUserUpdateDiskon,
                    AKTIF_PROMO = @AktifPromo,
                    PROMOVCR_AKTIF = @PromoVcrAktif,
                    PROMOVCR_MINTRANS = @PromoVcrMinTrans,
                    PROMOVCR_NOMINAL = @PromoVcrNominal,
                    PROMOVCR_MASA = @PromoVcrMasa
                """, new
            {
                req.NilaiPoin,
                req.MinBeliVoucher,
                HadiahMember = req.HadiahMember != 0 ? 1 : 0,
                PoinDariTotalJual = req.PoinDariTotalJual != 0 ? 1 : 0,
                Op = op,
                req.NominalPoin,
                req.PoinBonus,
                AktifLevel = req.AktifLevel != 0 ? 1 : 0,
                HrgLevelDgnPersen = req.HrgLevelDgnPersen != 0 ? 1 : 0,
                IjinUserUpdateDiskon = req.IjinUserUpdateDiskon != 0 ? 1 : 0,
                AktifPromo = req.AktifPromo != 0 ? 1 : 0,
                PromoVcrAktif = req.PromoVcrAktif != 0 ? 1 : 0,
                req.PromoVcrMinTrans,
                req.PromoVcrNominal,
                PromoVcrMasa = Math.Max(1, req.PromoVcrMasa)
            }, tx);
            await UserLogService.WriteAsync(conn, tx, userId, "SETING", $"Update Pengaturan Loyalitas (1 Poin=Rp {req.NilaiPoin:N0}, {op} Rp {req.NominalPoin:N0} => +{req.PoinBonus} poin)", "Update");
        });
        return Ok(ApiResponse<LoyaltySettingsDto>.Ok(req));
    }
}


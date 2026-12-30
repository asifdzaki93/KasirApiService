using System.Net;
using KasirApiService.Core.Config;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Host.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KasirApiService.Host.Controllers;

[ApiController]
[Route("api/admin/db-config")]
[AllowAnonymous]
public sealed class DbConfigController : ControllerBase
{
    public sealed record DbConfigUpdateRequest(
        string? SettingIniPath,
        string? DatabaseLoc,
        string? ComputerName,
        int? Port,
        bool SyncToSettingIni = false);

    private readonly IFirebirdDbFactory _db;
    private readonly DbOverrideStore _overrideStore;
    private readonly IConfiguration _config;

    public DbConfigController(IFirebirdDbFactory db, DbOverrideStore overrideStore, IConfiguration config)
    {
        _db = db;
        _overrideStore = overrideStore;
        _config = config;
    }

    public static bool IsLocalLoopbackRequest(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("CF-Connecting-IP")
            || ctx.Request.Headers.ContainsKey("X-Forwarded-For"))
            return false;

        var remoteIp = ctx.Connection.RemoteIpAddress;
        return remoteIp is not null && IPAddress.IsLoopback(remoteIp);
    }

    [HttpGet]
    public async Task<IActionResult> GetConfig()
    {
        if (!IsLocalLoopbackRequest(HttpContext))
            return StatusCode(403, ApiResponse<object>.Fail("Endpoint konfigurasi database hanya dapat diakses dari komputer lokal (localhost)."));

        var ov = _overrideStore.Load();
        var s = _db.Settings;
        var (ok, ver, err) = await _db.PingAsync();
        return Ok(ApiResponse<object>.Ok(new
        {
            SettingIniPath = ov?.SettingIniPath ?? s.ResolvedSettingIniPath ?? string.Empty,
            ResolvedSettingIniPath = s.ResolvedSettingIniPath ?? string.Empty,
            s.DatabaseLoc,
            s.ComputerName,
            s.Port,
            InstallRoot = s.ResolvedInstallRoot,
            DatabaseSource = s.DatabaseResolutionSource,
            OverrideFilePath = _overrideStore.FilePath,
            HasOverride = ov is not null,
            Connected = ok,
            FirebirdVersion = ver ?? string.Empty,
            Error = err ?? string.Empty
        }));
    }

    [HttpPost("test")]
    public async Task<IActionResult> TestConfig([FromBody] DbConfigUpdateRequest req)
    {
        if (!IsLocalLoopbackRequest(HttpContext))
            return StatusCode(403, ApiResponse<object>.Fail("Endpoint konfigurasi database hanya dapat diakses dari komputer lokal (localhost)."));

        var candidate = BuildCandidate(req);
        var testFactory = new FirebirdDbFactory(candidate);
        var (ok, ver, err) = await testFactory.PingAsync();
        return Ok(ApiResponse<object>.Ok(new
        {
            Connected = ok,
            FirebirdVersion = ver ?? string.Empty,
            Error = err ?? string.Empty,
            candidate.DatabaseLoc,
            SettingIniPath = candidate.ResolvedSettingIniPath ?? string.Empty,
            candidate.ComputerName,
            candidate.Port,
            DatabaseSource = candidate.DatabaseResolutionSource
        }));
    }

    [HttpPut]
    public async Task<IActionResult> UpdateConfig([FromBody] DbConfigUpdateRequest req)
    {
        if (!IsLocalLoopbackRequest(HttpContext))
            return StatusCode(403, ApiResponse<object>.Fail("Endpoint konfigurasi database hanya dapat diakses dari komputer lokal (localhost)."));

        var candidate = BuildCandidate(req);
        _overrideStore.Save(new DbPathOverride(
            string.IsNullOrWhiteSpace(req.SettingIniPath) ? null : req.SettingIniPath.Trim(),
            string.IsNullOrWhiteSpace(req.DatabaseLoc) ? null : req.DatabaseLoc.Trim(),
            string.IsNullOrWhiteSpace(req.ComputerName) ? null : req.ComputerName.Trim(),
            req.Port is > 0 and <= 65535 ? req.Port : null));

        bool iniSynced = false;
        if (req.SyncToSettingIni)
        {
            iniSynced = SettingIniSyncHelper.WritePathLoc(
                candidate.ComputerName,
                candidate.Port,
                candidate.DatabaseLoc,
                string.IsNullOrWhiteSpace(req.SettingIniPath) ? null : req.SettingIniPath.Trim());
        }

        _db.UpdateSettings(candidate);
        var (ok, ver, err) = await _db.PingAsync();
        return Ok(ApiResponse<object>.Ok(new
        {
            Saved = true,
            SettingIniSynced = iniSynced,
            Connected = ok,
            FirebirdVersion = ver ?? string.Empty,
            Error = err ?? string.Empty,
            candidate.DatabaseLoc,
            SettingIniPath = candidate.ResolvedSettingIniPath ?? string.Empty,
            candidate.ComputerName,
            candidate.Port,
            DatabaseSource = candidate.DatabaseResolutionSource
        }));
    }

    [HttpPost("auto-detect")]
    public async Task<IActionResult> AutoDetect()
    {
        if (!IsLocalLoopbackRequest(HttpContext))
            return StatusCode(403, ApiResponse<object>.Fail("Endpoint konfigurasi database hanya dapat diakses dari komputer lokal (localhost)."));

        _overrideStore.Clear();
        var detected = _overrideStore.ResolveEffectiveSettings(_config);
        _db.UpdateSettings(detected);
        var (ok, ver, err) = await _db.PingAsync();
        return Ok(ApiResponse<object>.Ok(new
        {
            Connected = ok,
            FirebirdVersion = ver ?? string.Empty,
            Error = err ?? string.Empty,
            detected.DatabaseLoc,
            SettingIniPath = detected.ResolvedSettingIniPath ?? string.Empty,
            detected.ComputerName,
            detected.Port,
            DatabaseSource = detected.DatabaseResolutionSource
        }));
    }

    private static FirebirdSettings BuildCandidate(DbConfigUpdateRequest req)
    {
        var ini = string.IsNullOrWhiteSpace(req.SettingIniPath) ? null : req.SettingIniPath.Trim();
        var s = SettingIniReader.Load(ini);
        if (!string.IsNullOrWhiteSpace(req.DatabaseLoc))
            s.DatabaseLoc = req.DatabaseLoc.Trim();
        if (!string.IsNullOrWhiteSpace(req.ComputerName))
            s.ComputerName = req.ComputerName.Trim();
        if (req.Port is > 0 and <= 65535)
            s.Port = req.Port.Value;
        s.DatabaseResolutionSource = "db_override.json";
        return s;
    }
}


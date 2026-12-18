using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using KasirApiService.Core.Services;
using KasirApiService.Host.Security;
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
    public async Task<IActionResult> Login([FromBody] LoginRequest req)
    {
        var (ok, user, menus, error) = await _auth.LoginAsync(req.UsrId, req.Password);
        if (!ok || user is null)
            return Unauthorized(ApiResponse<object>.Fail(error ?? "Login gagal."));

        var token = _jwt.GenerateToken(user);
        return Ok(ApiResponse<object>.Ok(new
        {
            Token = token,
            User = new { user.UsrId, user.KodeKaryawan, user.NamaKaryawan, user.UsrLevel },
            Menus = menus.Where(m => m.Tampil == 1)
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

    [HttpGet("app/health")]
    [AllowAnonymous]
    public async Task<IActionResult> Health()
    {
        var (connected, ver, err) = await _db.PingAsync();
        if (!connected)
            return StatusCode(503, ApiResponse<object>.Fail($"Firebird disconnected: {err}"));

        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var serverDate = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM GETSERVERDATE");
        return Ok(ApiResponse<object>.Ok(new
        {
            Status = "Healthy",
            FirebirdVersion = ver,
            Database = _db.Settings.DatabaseLoc,
            ServerDate = serverDate
        }));
    }

    [HttpGet("app/settings")]
    [Authorize]
    public async Task<IActionResult> GetSettings()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var seting = await conn.QueryFirstOrDefaultAsync<dynamic>("SELECT FIRST 1 * FROM SETING");
        return Ok(ApiResponse<object>.Ok(seting));
    }
}


using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using KasirApiService.Core.Services;
using Microsoft.IdentityModel.Tokens;

namespace KasirApiService.Host.Security;

public sealed class ApiSettings
{
    public int Port { get; set; } = 5050;
    public string BindAddress { get; set; } = "0.0.0.0";
    public string JwtSecret { get; set; } = "SIMPOS_KASIR_API_SECRET_KEY_CHANGE_IN_PRODUCTION_2026!";
    public string JwtIssuer { get; set; } = "KasirApiService";
    public string JwtAudience { get; set; } = "KasirClients";
    public int TokenExpiryHours { get; set; } = 24;
    public string[] CorsOrigins { get; set; } = ["*"];
}

public sealed class JwtAuthService
{
    private readonly ApiSettings _settings;

    public JwtAuthService(ApiSettings settings) => _settings = settings;

    public string GenerateToken(AuthUserDto user)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_settings.JwtSecret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.UsrId),
            new Claim(ClaimTypes.Name, user.NamaKaryawan),
            new Claim("kode_karyawan", user.KodeKaryawan),
            new Claim(ClaimTypes.Role, user.UsrLevel)
        };

        var token = new JwtSecurityToken(
            issuer: _settings.JwtIssuer,
            audience: _settings.JwtAudience,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(_settings.TokenExpiryHours),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}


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

    public string GenerateSupervisorOverrideToken(AuthUserDto supervisor)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_settings.JwtSecret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
            new Claim("typ", "supervisor_override"),
            new Claim("sup_id", supervisor.UsrId),
            new Claim("sup_name", supervisor.NamaKaryawan),
            new Claim("sup_level", supervisor.UsrLevel)
        };

        var token = new JwtSecurityToken(
            issuer: _settings.JwtIssuer,
            audience: _settings.JwtAudience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public bool TryValidateSupervisorOverrideToken(string? token, out string supervisorId, out string supervisorName)
    {
        supervisorId = string.Empty;
        supervisorName = string.Empty;
        if (string.IsNullOrWhiteSpace(token)) return false;

        try
        {
            var handler = new JwtSecurityTokenHandler();
            var parameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = _settings.JwtIssuer,
                ValidateAudience = true,
                ValidAudience = _settings.JwtAudience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_settings.JwtSecret)),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(1)
            };

            var principal = handler.ValidateToken(token.Trim(), parameters, out _);
            var typ = principal.FindFirst("typ")?.Value;
            var level = principal.FindFirst("sup_level")?.Value ?? string.Empty;
            bool isPriv = level.Equals("Administrator", StringComparison.OrdinalIgnoreCase)
                || level.Equals("Supervisor", StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(typ, "supervisor_override", StringComparison.Ordinal) || !isPriv)
                return false;

            supervisorId = principal.FindFirst("sup_id")?.Value ?? string.Empty;
            supervisorName = principal.FindFirst("sup_name")?.Value ?? supervisorId;
            return !string.IsNullOrWhiteSpace(supervisorId);
        }
        catch
        {
            return false;
        }
    }
}


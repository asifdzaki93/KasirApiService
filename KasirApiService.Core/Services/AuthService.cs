using Dapper;
using FirebirdSql.Data.FirebirdClient;
using KasirApiService.Core.Data;

namespace KasirApiService.Core.Services;

public sealed class AuthUserDto
{
    public string KodeKaryawan { get; set; } = string.Empty;
    public string UsrId { get; set; } = string.Empty;
    public string NamaKaryawan { get; set; } = string.Empty;
    public string UsrLevel { get; set; } = string.Empty;
    public int Aktif { get; set; }
    public string? PasswordHash { get; set; }
}

public sealed class MenuItemDto
{
    public string IdMenu { get; set; } = string.Empty;
    public int Urutan { get; set; }
    public string NamaMenu { get; set; } = string.Empty;
    public string CaptionMenu { get; set; } = string.Empty;
    public string MParent { get; set; } = "0";
    public int MLevel { get; set; }
    public int Tampil { get; set; }
}

public sealed class AuthService
{
    private readonly IFirebirdDbFactory _db;

    public AuthService(IFirebirdDbFactory db) => _db = db;

    public async Task EnsureAuthTableExistsAsync()
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var exists = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RDB$RELATIONS WHERE RDB$RELATION_NAME = 'API_USER_AUTH'");
        if (exists == 0)
        {
            await conn.ExecuteAsync("""
                CREATE TABLE API_USER_AUTH (
                    USR_ID VARCHAR(20) NOT NULL PRIMARY KEY,
                    PASSWORD_HASH VARCHAR(120) NOT NULL,
                    UPDATED_AT TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                )
                """);
        }
    }

    public async Task<(bool Ok, AuthUserDto? User, IReadOnlyList<MenuItemDto> Menus, string? Error)> LoginAsync(string usrId, string password)
    {
        await EnsureAuthTableExistsAsync();
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();

        var user = await conn.QueryFirstOrDefaultAsync<AuthUserDto>("""
            SELECT
                TRIM(u.KODE_KARYAWAN) AS KodeKaryawan,
                TRIM(u.USR_ID) AS UsrId,
                TRIM(u.NAMA_KARYAWAN) AS NamaKaryawan,
                TRIM(u.USR_LEVEL) AS UsrLevel,
                u.AKTIF AS Aktif,
                a.PASSWORD_HASH AS PasswordHash
            FROM USR_DATA u
            LEFT JOIN API_USER_AUTH a ON UPPER(TRIM(a.USR_ID)) = UPPER(TRIM(u.USR_ID))
            WHERE UPPER(TRIM(u.USR_ID)) = UPPER(@UsrId)
            """, new { UsrId = usrId.Trim() });

        if (user is null)
            return (false, null, [], "User tidak ditemukan.");
        if (user.Aktif != 1)
            return (false, null, [], "User tidak aktif.");

        if (string.IsNullOrEmpty(user.PasswordHash))
        {
            // Initial setup fallback: if no API password is set yet, allow setting it on first login if password matches UsrId or "admin123" for admin
            if (string.Equals(password, user.UsrId, StringComparison.OrdinalIgnoreCase) ||
                (string.Equals(user.UsrId, "admin", StringComparison.OrdinalIgnoreCase) && password == "admin123"))
            {
                var hash = BCrypt.Net.BCrypt.HashPassword(password);
                await conn.ExecuteAsync(
                    "INSERT INTO API_USER_AUTH (USR_ID, PASSWORD_HASH) VALUES (@UsrId, @Hash)",
                    new { user.UsrId, Hash = hash });
            }
            else
            {
                return (false, null, [], "Password API belum disetel untuk user ini. Gunakan password awal sama dengan USR_ID (atau hubungi Administrator).");
            }
        }
        else if (!BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
        {
            return (false, null, [], "Password salah.");
        }

        var menus = await GetUserMenusAsync(conn, user.UsrId, user.UsrLevel);
        return (true, user, menus, null);
    }

    public async Task<IReadOnlyList<MenuItemDto>> GetUserMenusAsync(string usrId, string usrLevel)
    {
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        return await GetUserMenusAsync(conn, usrId, usrLevel);
    }

    private static async Task<IReadOnlyList<MenuItemDto>> GetUserMenusAsync(FbConnection conn, string usrId, string usrLevel)
    {
        var rows = (await conn.QueryAsync<MenuItemDto>("""
            SELECT
                TRIM(m.IDMENU) AS IdMenu,
                m.URUTAN AS Urutan,
                TRIM(m.NAMA_MENU) AS NamaMenu,
                TRIM(m.CAPTION_MENU) AS CaptionMenu,
                TRIM(m.MPARENT) AS MParent,
                m.MLEVEL AS MLevel,
                COALESCE(um.TAMPIL, CASE WHEN UPPER(@UsrLevel) = 'ADMINISTRATOR' THEN 1 ELSE 0 END) AS Tampil
            FROM MENU m
            LEFT JOIN USR_MENU um ON TRIM(um.IDMENU) = TRIM(m.IDMENU) AND UPPER(TRIM(um.USR_ID)) = UPPER(@UsrId)
            ORDER BY m.URUTAN
            """, new { UsrId = usrId.Trim(), UsrLevel = usrLevel.Trim() })).ToList();

        return rows;
    }

    public async Task SetApiPasswordAsync(string usrId, string newPassword)
    {
        await EnsureAuthTableExistsAsync();
        var hash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            UPDATE OR INSERT INTO API_USER_AUTH (USR_ID, PASSWORD_HASH, UPDATED_AT)
            VALUES (@UsrId, @Hash, CURRENT_TIMESTAMP)
            MATCHING (USR_ID)
            """, new { UsrId = usrId.Trim(), Hash = hash });
    }
}


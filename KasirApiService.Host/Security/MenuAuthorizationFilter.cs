using System.Security.Claims;
using Dapper;
using KasirApiService.Core.Data;
using KasirApiService.Core.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace KasirApiService.Host.Security;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
public sealed class RequireMenuAttribute : TypeFilterAttribute
{
    public RequireMenuAttribute(params string[] idMenus) : base(typeof(MenuAuthorizationFilter))
    {
        Arguments = [idMenus];
    }
}

public sealed class MenuAuthorizationFilter : IAsyncActionFilter
{
    private readonly string[] _idMenus;
    private readonly IFirebirdDbFactory _db;

    public MenuAuthorizationFilter(string[] idMenus, IFirebirdDbFactory db)
    {
        _idMenus = idMenus is { Length: > 0 } ? idMenus : [];
        _db = db;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        if (user.Identity?.IsAuthenticated != true)
        {
            context.Result = new UnauthorizedObjectResult(ApiResponse<object>.Fail("Unauthorized."));
            return;
        }

        if (user.IsInRole("Administrator") || _idMenus.Length == 0)
        {
            await next();
            return;
        }

        var usrId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var allowedMenus = (await conn.QueryAsync<string>(
            "SELECT TRIM(IDMENU) FROM USR_MENU WHERE UPPER(TRIM(USR_ID)) = UPPER(@U) AND COALESCE(TAMPIL, 0) = 1",
            new { U = usrId.Trim() }))
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!_idMenus.Any(m => allowedMenus.Contains(m.Trim())))
        {
            context.Result = new ObjectResult(ApiResponse<object>.Fail($"Akses ditolak untuk menu {string.Join(" / ", _idMenus)}."))
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        await next();
    }
}


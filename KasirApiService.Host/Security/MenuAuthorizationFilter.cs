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
    public RequireMenuAttribute(string idMenu) : base(typeof(MenuAuthorizationFilter))
    {
        Arguments = [idMenu];
    }
}

public sealed class MenuAuthorizationFilter : IAsyncActionFilter
{
    private readonly string _idMenu;
    private readonly IFirebirdDbFactory _db;

    public MenuAuthorizationFilter(string idMenu, IFirebirdDbFactory db)
    {
        _idMenu = idMenu;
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

        if (user.IsInRole("Administrator"))
        {
            await next();
            return;
        }

        var usrId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        await using var conn = _db.CreateConnection();
        await conn.OpenAsync();
        var tampil = await conn.ExecuteScalarAsync<int?>(
            "SELECT FIRST 1 TAMPIL FROM USR_MENU WHERE UPPER(TRIM(USR_ID)) = UPPER(@U) AND UPPER(TRIM(IDMENU)) = UPPER(@M)",
            new { U = usrId.Trim(), M = _idMenu.Trim() });

        if (tampil != 1)
        {
            context.Result = new ObjectResult(ApiResponse<object>.Fail($"Akses ditolak untuk menu {_idMenu}."))
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        await next();
    }
}


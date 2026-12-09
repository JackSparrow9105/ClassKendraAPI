using ClassKendraAPI.Common;
using ClassKendraAPI.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Admin;

/// <summary>
/// ClassKendra's own admins (you, not a school's owner): the mobile numbers in appsettings Admin:Phones.
/// They sign in like everyone else (OTP + PIN) and get the Admin screen (/admin) to look after every school's plan.
/// </summary>
public static class AdminAccess
{
    private static HashSet<string> _phones = [];

    /// <summary>Called once at startup (Program.cs).</summary>
    public static void Load(IConfiguration config) =>
        _phones = (config.GetSection("Admin:Phones").Get<string[]>() ?? [])
            .Select(Phone.Normalise).OfType<string>().ToHashSet();

    public static bool IsAdminPhone(string? phone) => Phone.Normalise(phone) is { } p && _phones.Contains(p);
}

/// <summary>Only for ClassKendra admins (Admin:Phones). Everyone else gets 404, so the endpoints stay hidden.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class AdminOnlyAttribute : Attribute, IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var sp = context.HttpContext.RequestServices;
        var current = sp.GetRequiredService<CurrentUser>();
        var db = sp.GetRequiredService<ClassKendraContext>();
        var phone = current.IsAuthenticated && !current.IsSystem
            ? await db.Users.IgnoreQueryFilters().AsNoTracking()
                .Where(u => u.Id == current.UserId && u.IsActive).Select(u => u.Phone)
                .FirstOrDefaultAsync(context.HttpContext.RequestAborted)
            : null;
        if (!AdminAccess.IsAdminPhone(phone))
        {
            context.Result = new NotFoundResult();
            return;
        }
        await next();
    }
}

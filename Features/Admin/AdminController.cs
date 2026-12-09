using ClassKendraAPI.Common;
using ClassKendraAPI.Data;
using ClassKendraAPI.Features.Messages;
using ClassKendraAPI.Features.Subscriptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Admin;

// ---- Shapes that match models.ts (AdminSchool, AdminSchoolDetail, AdminPlan) ----
/// <param name="State">Trial, Active, Expired or Free (same rules as PlanService, 3 grace days).</param>
/// <param name="EndsOn">Trial end or the last paid day; null on Free.</param>
public record AdminSchoolDto(
    string Id, string Name, string OwnerName, string? OwnerPhone, string City, string InstitutionType,
    string PlanCode, string? PlanName, string State, string? EndsOn, int? DaysLeft,
    int Students, int MessagesUsed, int MessageLimit, string CreatedAt);

public record AdminPaymentDto(string Id, string PlanCode, string? PlanName, string Cycle, int Amount, string Status,
    string? PaidVia, string? Note, string? Start, string? End, string CreatedAt);

public record AdminSchoolDetail(AdminSchoolDto School, List<AdminPaymentDto> Payments);

public record AdminPlanDto(string Code, string Name, string InstitutionType, int Monthly, int Yearly, int MaxStudents, int Messages);

/// <param name="Months">1–36. 12, 24 or 36 are saved as Yearly.</param>
/// <param name="PaidVia">Cash, Bank, UPI, Cheque or Free.</param>
public record ActivateInput(string Plan, int Months, int Amount, string PaidVia, string? Note);

public record ExtendTrialInput(int Days);

/// <summary>
/// ClassKendra admin (Admin:Phones): every school's plan. Activate or extend a plan when a school pays by cash or bank
/// transfer, and give a school more trial days. Not tied to the admin's own centre.
/// </summary>
[ApiController]
[Route("api/v1/admin")]
[Authorize]
[SkipPlanCheck]
[AdminOnly]
public class AdminController(ClassKendraContext db, IServiceScopeFactory scopes, ILogger<AdminController> log) : ControllerBase
{
    /// <summary>GET /admin/schools?search= — every centre, ending soonest first (expired and Free last).</summary>
    [HttpGet("schools")]
    public async Task<ActionResult<List<AdminSchoolDto>>> Schools([FromQuery] string? search, CancellationToken ct)
    {
        var q = db.Tenants.IgnoreQueryFilters().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            var phoneTenants = db.Users.IgnoreQueryFilters().Where(u => u.Phone.Contains(s)).Select(u => u.TenantId);
            q = q.Where(t => t.Name.Contains(s) || t.OwnerName.Contains(s) || t.City.Contains(s) || phoneTenants.Contains(t.Id));
        }
        var ids = await q.Select(t => t.Id).Take(500).ToListAsync(ct);
        var rows = await RowsAsync(ids, ct);
        return rows
            .OrderBy(r => r.State switch { "Trial" or "Active" => 0, "Expired" => 1, _ => 2 })
            .ThenBy(r => r.DaysLeft ?? int.MaxValue)
            .ThenBy(r => r.Name)
            .ToList();
    }

    /// <summary>GET /admin/schools/{id} — one school and every plan payment (newest first).</summary>
    [HttpGet("schools/{id:guid}")]
    public async Task<ActionResult<AdminSchoolDetail>> School(Guid id, CancellationToken ct)
    {
        var row = (await RowsAsync([id], ct)).FirstOrDefault();
        if (row is null) return NotFound(new { message = "School not found." });
        var payments = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == id)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => new AdminPaymentDto(s.Id.ToString(), s.PlanCode, s.PlanCodeNavigation.Name, s.Cycle, s.Amount, s.Status,
                s.PaidVia, s.Note,
                s.CurrentPeriodStart == null ? null : s.CurrentPeriodStart.Value.ToString("yyyy-MM-dd"),
                s.CurrentPeriodEnd == null ? null : s.CurrentPeriodEnd.Value.ToString("yyyy-MM-dd"),
                Utc(s.CreatedAt)))
            .ToListAsync(ct);
        return new AdminSchoolDetail(row, payments);
    }

    /// <summary>GET /admin/plans — every active paid plan, schools and coaching.</summary>
    [HttpGet("plans")]
    public async Task<ActionResult<List<AdminPlanDto>>> Plans(CancellationToken ct) =>
        await db.Plans.AsNoTracking()
            .Where(p => p.IsActive && p.Code != MessageService.TrialPlanCode && p.MonthlyPrice > 0)
            .OrderBy(p => p.InstitutionType).ThenBy(p => p.SortOrder)
            .Select(p => new AdminPlanDto(p.Code, p.Name, p.InstitutionType, p.MonthlyPrice, p.YearlyPrice, p.MaxStudents, p.MessageLimit))
            .ToListAsync(ct);

    /// <summary>
    /// POST /admin/schools/{id}/activate { plan, months, amount, paidVia, note } — the school paid us outside the app.
    /// Adds the months after its current paid period (or from today), like an online renewal.
    /// </summary>
    [HttpPost("schools/{id:guid}/activate")]
    public async Task<ActionResult<AdminSchoolDetail>> Activate(Guid id, ActivateInput input, CancellationToken ct)
    {
        var tenant = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Id == id).Select(t => new { t.Name, t.InstitutionType }).FirstOrDefaultAsync(ct);
        if (tenant is null) return NotFound(new { message = "School not found." });

        var plan = await db.Plans.AsNoTracking().FirstOrDefaultAsync(p => p.Code == input.Plan && p.IsActive, ct);
        if (plan is null || plan.Code == MessageService.TrialPlanCode || plan.MonthlyPrice <= 0)
            return BadRequest(new { message = "Choose a paid plan." });
        if (plan.InstitutionType != tenant.InstitutionType)
            return BadRequest(new { message = $"{plan.Name} is a {plan.InstitutionType} plan; this is a {tenant.InstitutionType}." });
        if (input.Months is < 1 or > 36) return BadRequest(new { message = "Months must be 1 to 36." });
        if (input.Amount < 0) return BadRequest(new { message = "Amount can't be negative." });
        var paidVia = PaidVia.Manual.FirstOrDefault(v => string.Equals(v, input.PaidVia, StringComparison.OrdinalIgnoreCase));
        if (paidVia is null) return BadRequest(new { message = "Paid by: Cash, Bank, UPI, Cheque or Free." });

        await TenantScope.RunAsync(scopes, id, sp => sp.GetRequiredService<SubscriptionService>()
            .ActivateManualAsync(plan.Code, input.Months, input.Amount, paidVia, input.Note, ct));
        log.LogInformation("Admin activated {Plan} for {Months} months for centre {Tenant} ({PaidVia}, {Amount})",
            plan.Code, input.Months, id, paidVia, input.Amount);
        return await School(id, ct);
    }

    /// <summary>POST /admin/schools/{id}/extend-trial { days } — more free-trial days (from today if it already ended).</summary>
    [HttpPost("schools/{id:guid}/extend-trial")]
    public async Task<ActionResult<AdminSchoolDetail>> ExtendTrial(Guid id, ExtendTrialInput input, CancellationToken ct)
    {
        if (input.Days is < 1 or > 90) return BadRequest(new { message = "Days must be 1 to 90." });
        var tenant = await db.Tenants.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is null) return NotFound(new { message = "School not found." });
        if (tenant.PlanCode != MessageService.TrialPlanCode
            || await db.Subscriptions.IgnoreQueryFilters().AnyAsync(s => s.TenantId == id && s.Status == PlanStates.Active, ct))
            return BadRequest(new { message = "This school is past its trial. Use Activate plan instead." });

        var today = Clock.Today;
        tenant.TrialEndsOn = (tenant.TrialEndsOn >= today ? tenant.TrialEndsOn : today).AddDays(input.Days);
        tenant.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        log.LogInformation("Admin extended the trial of centre {Tenant} to {End}", id, tenant.TrialEndsOn);
        return await School(id, ct);
    }

    private async Task<List<AdminSchoolDto>> RowsAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var today = Clock.Today;

        var tenants = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.Name, t.OwnerName, t.City, t.InstitutionType, t.PlanCode, t.TrialEndsOn,
                t.MessagesUsed, t.MessageLimit, t.MessagesPeriodStart, t.CreatedAt })
            .ToListAsync(ct);
        var lastPaid = (await db.Subscriptions.IgnoreQueryFilters().AsNoTracking()
                .Where(s => ids.Contains(s.TenantId) && s.Status == PlanStates.Active && s.CurrentPeriodEnd != null)
                .Select(s => new { s.TenantId, s.PlanCode, s.CurrentPeriodEnd })
                .ToListAsync(ct))
            .GroupBy(s => s.TenantId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CurrentPeriodEnd).First());
        var owners = (await db.Users.IgnoreQueryFilters().AsNoTracking()
                .Where(u => u.TenantId != null && ids.Contains(u.TenantId.Value) && u.Role == "Owner" && u.IsActive)
                .Select(u => new { TenantId = u.TenantId!.Value, u.Phone })
                .ToListAsync(ct))
            .GroupBy(u => u.TenantId).ToDictionary(g => g.Key, g => g.First().Phone);
        var students = await db.Students.IgnoreQueryFilters().AsNoTracking()
            .Where(s => ids.Contains(s.TenantId) && s.IsActive)
            .GroupBy(s => s.TenantId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var planNames = await db.Plans.AsNoTracking().ToDictionaryAsync(p => p.Code, p => p.Name, ct);

        var monthStart = new DateOnly(today.Year, today.Month, 1);
        return tenants.Select(t =>
        {
            lastPaid.TryGetValue(t.Id, out var sub);
            string state; DateOnly? ends; string code = t.PlanCode;
            if (sub is not null && sub.CurrentPeriodEnd!.Value.AddDays(PlanService.GraceDays) >= today)
                (state, ends, code) = (PlanStates.Active, sub.CurrentPeriodEnd, sub.PlanCode);
            else if (sub is null && t.PlanCode == MessageService.TrialPlanCode && t.TrialEndsOn.AddDays(PlanService.GraceDays) >= today)
                (state, ends) = (PlanStates.Trial, t.TrialEndsOn);
            else if (t.PlanCode == PlanStates.FreePlanCode)
                (state, ends) = (PlanStates.Free, null);
            else
                (state, ends) = (PlanStates.Expired, sub?.CurrentPeriodEnd ?? t.TrialEndsOn);

            var trial = t.PlanCode == MessageService.TrialPlanCode;
            var used = trial || t.MessagesPeriodStart >= monthStart ? t.MessagesUsed : 0;
            return new AdminSchoolDto(
                t.Id.ToString(), t.Name, t.OwnerName, owners.GetValueOrDefault(t.Id), t.City ?? "", t.InstitutionType,
                code, planNames.GetValueOrDefault(code) ?? (trial ? "Free trial" : code), state,
                ends?.ToString("yyyy-MM-dd"), ends is DateOnly e ? e.DayNumber - today.DayNumber : null,
                students.GetValueOrDefault(t.Id), used,
                trial ? MessageService.TrialLimit(HttpContext.RequestServices.GetRequiredService<IConfiguration>()) : t.MessageLimit,
                Utc(t.CreatedAt));
        }).ToList();
    }

    private static string Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc).ToString("O");
}

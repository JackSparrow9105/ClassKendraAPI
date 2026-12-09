using ClassKendraAPI.Common;
using ClassKendraAPI.Data;
using ClassKendraAPI.Data.Entities;
using ClassKendraAPI.Features.OnlinePayments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Subscriptions;

// Matches Plan in models.ts. MaxStudents lets the app show the price per student; Monthly 0 = the Free plan.
public record PlanDto(string Code, string Name, string Students, int Monthly, int Yearly, int Messages, bool? Popular,
    int MaxStudents);
public record CheckoutInput(string Plan, string Cycle);
public record CheckoutResponse(string PaymentUrl);

/// <summary>
/// The centre's own ClassKendra plan. Prices live in the Plans table so they can change without a release.
/// Checkout = a Razorpay Payment Link; when it is paid, the Razorpay webhook (payment_link.paid)
/// switches the plan on. The link id is kept in Subscriptions.RazorpaySubscriptionId.
/// </summary>
[ApiController]
[Route("api/v1/billing")]
[Authorize(Roles = "Owner")]
[SkipPlanCheck]
public class BillingController(ClassKendraContext db, CurrentUser current, RazorpayClient razorpay,
                               IConfiguration config, ILogger<BillingController> log) : ControllerBase
{
    /// <summary>GET /billing/plans — coaching or school plans, for the signed-in centre.</summary>
    [HttpGet("plans")]
    public async Task<ActionResult<List<PlanDto>>> Plans(CancellationToken ct)
    {
        var type = await db.Tenants.AsNoTracking().Select(t => t.InstitutionType).FirstOrDefaultAsync(ct) ?? "Coaching";
        return await db.Plans.AsNoTracking()
            .Where(p => p.IsActive && p.Code != "Trial" && p.InstitutionType == type)
            .OrderBy(p => p.SortOrder)
            .Select(p => new PlanDto(p.Code, p.Name, p.StudentsLabel, p.MonthlyPrice, p.YearlyPrice, p.MessageLimit,
                p.IsPopular ? true : null, p.MaxStudents))
            .ToListAsync(ct);
    }

    /// <summary>POST /billing/checkout { plan, cycle: monthly|yearly } → { paymentUrl } (the app redirects there).</summary>
    [HttpPost("checkout")]
    public async Task<ActionResult<CheckoutResponse>> Checkout(CheckoutInput input, CancellationToken ct)
    {
        if (current.TenantId is not Guid tenantId) return BadRequest(new { message = "Set up your centre first." });
        if (!razorpay.IsConfigured) return BadRequest(new { message = "Online payment is not switched on yet. Please contact us on WhatsApp." });

        var cycle = input.Cycle?.ToLowerInvariant() switch { "monthly" => "Monthly", "yearly" => "Yearly", _ => null };
        if (cycle is null) return BadRequest(new { message = "Choose monthly or yearly." });

        var plan = await db.Plans.AsNoTracking().FirstOrDefaultAsync(p => p.Code == input.Plan && p.IsActive, ct);
        if (plan is null || plan.Code == "Trial") return BadRequest(new { message = "That plan is not available." });
        if (plan.MonthlyPrice <= 0) return BadRequest(new { message = "The Free plan needs no payment. Your centre moves to it by itself when the trial ends." });

        var students = await db.Students.CountAsync(s => s.IsActive, ct);
        if (plan.MaxStudents > 0 && students > plan.MaxStudents)
            return BadRequest(new { message = $"You have {students:N0} students; {plan.Name} allows {plan.MaxStudents:N0}. Choose a bigger plan." });

        var amount = cycle == "Yearly" ? plan.YearlyPrice : plan.MonthlyPrice;
        var tenant = await db.Tenants.AsNoTracking().Select(t => new { t.Name }).FirstAsync(ct);
        var phone = await db.Users.AsNoTracking().Where(u => u.Id == current.UserId).Select(u => u.Phone).FirstOrDefaultAsync(ct);
        var back = $"{(config["App:PublicUrl"] ?? "").TrimEnd('/')}/plans";

        PaymentLink link;
        try
        {
            link = await razorpay.CreatePaymentLinkAsync(amount,
                $"ClassKendra {plan.Name} plan ({cycle.ToLowerInvariant()}) · {tenant.Name}", phone, back,
                new() { ["kind"] = "subscription", ["tenantId"] = tenantId.ToString(), ["plan"] = plan.Code }, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            log.LogError(ex, "Razorpay payment link failed for tenant {Tenant}", tenantId);
            return StatusCode(502, new { message = "Online payment is not working right now. Please try again in a few minutes." });
        }

        db.Subscriptions.Add(new Subscription
        {
            TenantId = tenantId,
            PlanCode = plan.Code,
            Cycle = cycle,
            Amount = amount,
            Status = SubscriptionService.Created,
            RazorpaySubscriptionId = link.Id,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return new CheckoutResponse(link.ShortUrl);
    }
}

public class SubscriptionService(ClassKendraContext db, CurrentUser current)
{
    public const string Created = "Created";

    /// <summary>Turns a paid plan link into an active plan. Safe to call twice.</summary>
    public async Task<bool> ActivateAsync(string razorpayId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var sub = await db.Subscriptions
            .FromSqlInterpolated($"SELECT * FROM Subscriptions WITH (UPDLOCK, ROWLOCK) WHERE RazorpaySubscriptionId = {razorpayId}")
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(ct);
        if (sub is null) return false;

        if (current.TenantId is null) current.ActAsTenant(sub.TenantId);
        else if (current.TenantId != sub.TenantId) return false;

        if (sub.Status == PlanStates.Active) return true;

        sub.PaidVia ??= PaidVia.Razorpay;
        await StartPeriodAsync(sub, string.Equals(sub.Cycle, "Yearly", StringComparison.OrdinalIgnoreCase) ? 12 : 1, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Admin screen: the school paid by cash / bank transfer / UPI to us (or gets time free). Adds `months` of the plan
    /// after the current paid period (or from today). The centre must be the current tenant (TenantScope).
    /// </summary>
    public async Task<Subscription> ActivateManualAsync(string planCode, int months, int amount, string paidVia,
        string? note, CancellationToken ct)
    {
        if (current.TenantId is not Guid tenantId) throw new InvalidOperationException("No centre chosen");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var sub = new Subscription
        {
            TenantId = tenantId,
            PlanCode = planCode,
            Cycle = months % 12 == 0 ? "Yearly" : "Monthly",
            Amount = amount,
            Status = SubscriptionService.Created,
            PaidVia = paidVia,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim()[..Math.Min(note.Trim().Length, 200)],
            CreatedAt = DateTime.UtcNow
        };
        db.Subscriptions.Add(sub);
        await StartPeriodAsync(sub, months, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return sub;
    }

    /// <summary>
    /// Switches the plan on for `months`, starting the day after the last paid period ends (renewing early adds time)
    /// or today. Sets the centre's plan and message limit. Caller saves.
    /// </summary>
    private async Task StartPeriodAsync(Subscription sub, int months, CancellationToken ct)
    {
        var today = Clock.Today;
        var lastEnd = await db.Subscriptions
            .Where(s => s.Status == PlanStates.Active && s.CurrentPeriodEnd != null)
            .MaxAsync(s => s.CurrentPeriodEnd, ct);
        var start = lastEnd is DateOnly e && e >= today ? e.AddDays(1) : today;   // renewing early adds time

        sub.Status = PlanStates.Active;
        sub.CurrentPeriodStart = start;
        sub.CurrentPeriodEnd = start.AddMonths(months).AddDays(-1);

        var plan = await db.Plans.FirstAsync(p => p.Code == sub.PlanCode, ct);
        var tenant = await db.Tenants.FirstAsync(t => t.Id == sub.TenantId, ct);
        // Leaving the free trial: the plan's monthly message count starts from 0 (trial messages don't count against it).
        if (tenant.PlanCode == ClassKendraAPI.Features.Messages.MessageService.TrialPlanCode)
        {
            tenant.MessagesUsed = 0;
            tenant.MessagesPeriodStart = new DateOnly(today.Year, today.Month, 1);
        }
        tenant.PlanCode = plan.Code;
        tenant.MessageLimit = plan.MessageLimit;
        tenant.UpdatedAt = DateTime.UtcNow;
    }
}

/// <summary>Subscriptions.PaidVia: how a plan was paid (Database/2026-12-11-plan-admin-renewals.sql).</summary>
public static class PaidVia
{
    public const string Razorpay = "Razorpay";
    public const string Cash = "Cash";
    public const string Bank = "Bank";
    public const string Upi = "UPI";
    public const string Cheque = "Cheque";
    /// <summary>Given free by the admin (no payment).</summary>
    public const string Free = "Free";

    public static readonly string[] Manual = [Cash, Bank, Upi, Cheque, Free];
}

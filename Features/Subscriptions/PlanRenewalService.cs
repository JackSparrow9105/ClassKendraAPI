using ClassKendraAPI.Common;
using ClassKendraAPI.Data;
using ClassKendraAPI.Features.Messages;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Subscriptions;

/// <summary>
/// WhatsApp to the owner(s) before the centre's paid plan or free trial ends: on the days in appsettings
/// Plans:RenewalReminderDays (default 7 and 1 days before). Run by DailyJobsWorker once a day for every centre.
/// At most one round per centre per day (safe if the job runs twice). The app shows the same in its banner.
/// </summary>
public class PlanRenewalService(ClassKendraContext db, PlanService plans, MessageService messages, IConfiguration config,
                                ILogger<PlanRenewalService> log)
{
    public static readonly int[] DefaultDays = [7, 1];

    /// <summary>Messages queued (0 when today is not a reminder day).</summary>
    public async Task<int> SendAsync(CancellationToken ct)
    {
        var plan = await plans.GetAsync(ct);
        if (plan?.EndsOn is not DateOnly ends || plan.State is not (PlanStates.Trial or PlanStates.Active)) return 0;

        var today = Clock.Today;
        var daysLeft = ends.DayNumber - today.DayNumber;
        var days = config.GetSection("Plans:RenewalReminderDays").Get<int[]>() is { Length: > 0 } d ? d : DefaultDays;
        if (!days.Contains(daysLeft)) return 0;

        var dayStartUtc = today.ToDateTime(TimeOnly.MinValue) - TimeSpan.FromHours(5.5);
        if (await db.Messages.AnyAsync(m => m.Type == MessageTypes.PlanRenewal && m.CreatedAt >= dayStartUtc, ct)) return 0;

        var owners = await db.Users.AsNoTracking()
            .Where(u => u.Role == "Owner" && u.IsActive)
            .Select(u => new { u.Name, u.Phone })
            .ToListAsync(ct);
        var planText = plan.State == PlanStates.Trial ? "free trial" : $"{plan.PlanName} plan";

        var sent = 0;
        foreach (var o in owners)
            if (await messages.QueuePlanRenewalAsync(o.Name, o.Phone, planText, ends, ct)) sent++;
        if (sent > 0) log.LogInformation("Plan-ending reminder ({Days} days left) sent to {Count} owner(s)", daysLeft, sent);
        return sent;
    }
}

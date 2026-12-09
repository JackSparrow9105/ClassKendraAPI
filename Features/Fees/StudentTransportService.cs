using ClassKendraAPI.Common;
using ClassKendraAPI.Data;
using ClassKendraAPI.Data.Entities;
using ClassKendraAPI.Features.Activity;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Fees;

/// <param name="Slab">"3–7 km" under a distance plan, null under Flat.</param>
/// <param name="MonthlyAmount">What a whole month costs now (before discounts), null when it can't be priced.</param>
public record StudentTransportDto(string Id, string StartDate, string? EndDate, decimal? DistanceKm, string? Slab, int? MonthlyAmount);

/// <summary>
/// Starting, changing and stopping a student's transport. Every change is a dated period (StudentTransport),
/// so bills already raised keep the price they were raised at:
///  - start:  a new period from a date (earlier months of the session are billed straight away)
///  - change: a new distance from the 1st of a month (this month's unpaid bill is re-priced; earlier ones never)
///  - stop:   the last day; that month is charged in full, unpaid bills for later months are cancelled
/// The transport fee's tick on the student (StudentOptionalFeeHeads) is kept in step: ticked while a period is open.
/// </summary>
public class StudentTransportService(ClassKendraContext db, CurrentUser current, AuditService audit)
{
    public Task<FeeHead?> TransportHeadAsync(CancellationToken ct) =>
        db.FeeHeads.FirstOrDefaultAsync(h => h.IsTransport && !h.IsDeleted && h.Kind == null, ct);

    /// <summary>The model (Flat or DistanceSlab) in force in this month, or of a scheduled plan after it.</summary>
    public async Task<bool> NeedsDistanceAsync(DateOnly from, CancellationToken ct)
    {
        var first = new DateOnly(from.Year, from.Month, 1);
        var plans = await db.TransportFeePlans.AsNoTracking().ToListAsync(ct);
        return plans.Where(p => p.EffectiveFrom > first).Any(p => p.Model == TransportModels.DistanceSlab)
               || TransportPricing.PlanFor(plans, first)?.Model == TransportModels.DistanceSlab;
    }

    public static string? CheckKm(decimal? km)
    {
        if (km is null) return null;
        if (km < 0 || km > 999) return "Enter the distance in km (0 to 999).";
        if (decimal.Round(km.Value, 1) != km) return "Use at most one decimal place for km (e.g. 4.5).";
        return null;
    }

    /// <summary>Starts transport from a date. Error message, or null.</summary>
    public async Task<string?> StartAsync(Student s, DateOnly start, decimal? km, CancellationToken ct)
    {
        if (await TransportHeadAsync(ct) is not { } head) return "Set up a transport fee first (Fees → Fee setup).";
        if (CheckKm(km) is { } kmError) return kmError;
        if (km is null && await NeedsDistanceAsync(start, ct)) return "Enter how far the student lives (km): transport is charged by distance.";
        if (start < s.JoinedOn) return "Transport can't start before the student joined.";
        if (start > Clock.Today.AddMonths(6)) return "Transport can start at most 6 months ahead.";

        var periods = await db.StudentTransports.Where(t => t.StudentId == s.Id).ToListAsync(ct);
        if (periods.Any(p => p.EndDate is null)) return $"{s.Name} already uses transport.";
        if (periods.Any(p => p.EndDate >= start)) return "This overlaps an earlier transport period. Choose a later start date.";

        db.StudentTransports.Add(new StudentTransport
        {
            TenantId = s.TenantId, StudentId = s.Id, StartDate = start, DistanceKm = km,
            ByUserId = current.UserId, ByName = await audit.UserNameAsync(ct)
        });
        await Tick(s.Id, head.Id, true, ct);
        await audit.AddAsync(AuditActions.TransportChanged, "Student", s.Id,
            $"{s.Name} started transport on {start:dd/MM/yyyy}" + (km is decimal d ? $" ({TransportPricing.Km(d)} km)" : ""),
            null, null, ct);
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>A new distance from the 1st of a month (this month or later). Error message, or null.</summary>
    public async Task<string?> ChangeDistanceAsync(Student s, decimal km, DateOnly fromMonth, CancellationToken ct)
    {
        if (CheckKm(km) is { } kmError) return kmError;
        var from = new DateOnly(fromMonth.Year, fromMonth.Month, 1);
        var thisMonth = new DateOnly(Clock.Today.Year, Clock.Today.Month, 1);
        if (from < thisMonth) return "A new distance can apply from this month at the earliest. Bills already raised don't change.";

        var open = await db.StudentTransports.FirstOrDefaultAsync(t => t.StudentId == s.Id && t.EndDate == null, ct);
        if (open is null) return $"{s.Name} doesn't use transport now.";
        if (open.DistanceKm == km) return null;
        var was = open.DistanceKm;
        var byName = await audit.UserNameAsync(ct);

        if (from <= open.StartDate)
        {
            open.DistanceKm = km;   // transport hasn't started yet by then: just correct it
        }
        else
        {
            open.EndDate = from.AddDays(-1);
            db.StudentTransports.Add(new StudentTransport
            {
                TenantId = s.TenantId, StudentId = s.Id, StartDate = from, DistanceKm = km,
                ByUserId = current.UserId, ByName = byName
            });
        }

        // This month's transport bill with no money on it yet is raised again at the new distance.
        if (from == thisMonth && await TransportHeadAsync(ct) is { } head)
        {
            var key = thisMonth.ToString("yyyy-MM");
            await db.FeeDues
                .Where(d => d.StudentId == s.Id && d.FeeHeadId == head.Id && d.Period == key
                            && d.PaidAmount == 0 && d.Status == DueStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, DueStatus.Cancelled)
                                          .SetProperty(d => d.CancelledAt, DateTime.UtcNow), ct);
        }

        await audit.AddAsync(AuditActions.TransportChanged, "Student", s.Id,
            $"{s.Name}'s transport distance changed from {(was is decimal w ? TransportPricing.Km(w) + " km" : "not set")} " +
            $"to {TransportPricing.Km(km)} km from {from:MMM yyyy}",
            null, null, ct);
        await db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>
    /// Stops transport after this day. The month it stops in is charged in full; unpaid transport bills for later
    /// months are cancelled. Returns (error, bills cancelled).
    /// </summary>
    public async Task<(string? Error, int Cancelled)> StopAsync(Student s, DateOnly end, CancellationToken ct, bool log = true, bool untick = true)
    {
        var open = await db.StudentTransports.FirstOrDefaultAsync(t => t.StudentId == s.Id && t.EndDate == null, ct);
        if (open is null) return (null, 0);
        var head = await TransportHeadAsync(ct);

        if (end < open.StartDate) db.StudentTransports.Remove(open);   // stopped before it began: as if it never started
        else open.EndDate = end;
        if (head is not null && untick) await Tick(s.Id, head.Id, false, ct);

        var cancelled = 0;
        if (head is not null)
        {
            // Bills for months after the stop month (or, if it never began, from its first month) with no money on them.
            var lastMonth = (end < open.StartDate ? open.StartDate.AddMonths(-1) : end).ToString("yyyy-MM");
            var bills = await db.FeeDues
                .Where(d => d.StudentId == s.Id && d.FeeHeadId == head.Id && d.PaidAmount == 0 && d.Status != DueStatus.Cancelled)
                .ToListAsync(ct);
            foreach (var d in bills.Where(d => string.CompareOrdinal(d.Period, lastMonth) > 0))
            {
                d.Status = DueStatus.Cancelled;
                d.CancelledAt = DateTime.UtcNow;
                cancelled++;
            }
        }

        if (log)
            await audit.AddAsync(AuditActions.TransportChanged, "Student", s.Id,
                $"{s.Name} stopped transport after {end:dd/MM/yyyy}" + (cancelled > 0 ? $" · {cancelled} unpaid bill(s) cancelled" : ""),
                null, null, ct);
        await db.SaveChangesAsync(ct);
        return (null, cancelled);
    }

    /// <summary>Current (or upcoming) period first, then the rest newest first, with today's slab and monthly amount.</summary>
    public async Task<List<StudentTransportDto>> ListAsync(Student s, CancellationToken ct)
    {
        var periods = await db.StudentTransports.AsNoTracking().Where(t => t.StudentId == s.Id)
            .OrderByDescending(t => t.StartDate).ToListAsync(ct);
        if (periods.Count == 0) return [];
        var plans = await db.TransportFeePlans.AsNoTracking().Include(p => p.Slabs).ToListAsync(ct);
        var head = await db.FeeHeads.AsNoTracking().Include(h => h.FeeHeadAmounts)
            .FirstOrDefaultAsync(h => h.IsTransport && !h.IsDeleted && h.Kind == null, ct);
        var flat = head?.FeeHeadAmounts.FirstOrDefault(a => a.BatchId == s.BatchId)?.Amount ?? 0;

        return periods.Select(p =>
        {
            var month = p.EndDate is null && p.StartDate < Clock.Today ? Clock.Today : p.StartDate;
            var plan = TransportPricing.PlanFor(plans, month);
            string? slab = null;
            int? amount = null;
            if (plan?.Model == TransportModels.DistanceSlab)
            {
                if (p.DistanceKm is decimal km && TransportPricing.SlabFor(plan, km) is { } sl)
                {
                    slab = TransportPricing.SlabLabel(sl);
                    amount = sl.MonthlyAmount;
                }
            }
            else if (flat > 0) amount = flat;
            return new StudentTransportDto(p.Id.ToString(), p.StartDate.ToString("yyyy-MM-dd"), p.EndDate?.ToString("yyyy-MM-dd"),
                p.DistanceKm, slab, amount);
        }).ToList();
    }

    private async Task Tick(Guid studentId, Guid headId, bool on, CancellationToken ct)
    {
        var s = await db.Students.Include(x => x.FeeHeads).FirstAsync(x => x.Id == studentId, ct);
        var has = s.FeeHeads.Any(h => h.Id == headId);
        if (on && !has) s.FeeHeads.Add(await db.FeeHeads.FirstAsync(h => h.Id == headId, ct));
        if (!on && has) s.FeeHeads.Remove(s.FeeHeads.First(h => h.Id == headId));
    }
}

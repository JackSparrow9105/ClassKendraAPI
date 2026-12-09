using System.Globalization;
using ClassKendraAPI.Common;
using ClassKendraAPI.Data;
using ClassKendraAPI.Data.Entities;
using ClassKendraAPI.Features.Activity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Fees;

// ---- Shapes that match models.ts (TransportSetup, TransportPlan, TransportSlab, TransportPlanInput) ----
/// <param name="ToKm">Null = "and above" (only the last slab).</param>
public record TransportSlabDto(decimal FromKm, decimal? ToKm, int MonthlyAmount);
/// <param name="EffectiveFrom">"yyyy-MM": the plan applies from the 1st of this month.</param>
/// <param name="Status">Past, Current or Scheduled.</param>
public record TransportPlanDto(string Id, string Model, string EffectiveFrom, List<TransportSlabDto> Slabs, string ByName, string Status);
public record TransportRiderDto(string Id, string Name, string BatchName);
/// <param name="TransportHeadId">The fee marked as transport in fee setup; null = none yet (nothing can be priced).</param>
/// <param name="Current">The plan in force this month (null = none yet: priced as Flat).</param>
/// <param name="MissingDistance">Students on transport with no km yet (needed before switching to distance slabs).</param>
public record TransportSetupDto(string? TransportHeadId, string? TransportHeadName, TransportPlanDto? Current,
    TransportPlanDto? Scheduled, List<TransportPlanDto> Past, int Riders, List<TransportRiderDto> MissingDistance);
/// <param name="Model">Flat or DistanceSlab.</param>
/// <param name="EffectiveFrom">"yyyy-MM", next month or later.</param>
public record TransportPlanInput(string Model, string EffectiveFrom, List<TransportSlabDto>? Slabs);

/// <summary>
/// How the school charges transport: Flat (one amount per class, set in fee setup) or Distance slab (₹ per month by km).
/// Every change is a new plan from the 1st of a coming month, so bills already raised never change.
/// Schools only.
/// </summary>
[ApiController]
[Route("api/v1/fees/transport")]
[Authorize(Roles = "Owner,Staff")]
public class TransportController(ClassKendraContext db, CurrentUser current, AuditService audit) : ControllerBase
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>GET /fees/transport → TransportSetup</summary>
    [HttpGet]
    public async Task<ActionResult<TransportSetupDto>> Get(CancellationToken ct)
    {
        if (!await IsSchoolAsync(ct)) return BadRequest(new { message = "Transport fees are for schools." });
        return await Load(ct);
    }

    /// <summary>
    /// PUT /fees/transport { model, effectiveFrom, slabs } → TransportSetup
    /// Saves the plan from that month (replacing a plan already scheduled for the same month).
    /// Switching to distance slabs is refused while a student on transport has no km.
    /// </summary>
    [HttpPut]
    [Authorize(Roles = "Owner")]
    public async Task<ActionResult<TransportSetupDto>> Save(TransportPlanInput input, CancellationToken ct)
    {
        if (current.TenantId is not Guid tenantId) return BadRequest(new { message = "Set up your centre first." });
        if (!await IsSchoolAsync(ct)) return BadRequest(new { message = "Transport fees are for schools." });
        if (!await db.FeeHeads.AnyAsync(h => h.IsTransport && !h.IsDeleted && h.Kind == null, ct))
            return BadRequest(new { message = "Mark one of your fees as the transport fee in fee setup first." });

        if (!TransportModels.All.Contains(input.Model)) return BadRequest(new { message = "Choose Flat or Distance slab." });
        if (!DateOnly.TryParseExact((input.EffectiveFrom ?? "") + "-01", "yyyy-MM-dd", En, DateTimeStyles.None, out var from))
            return BadRequest(new { message = "Choose the month the new rates start." });
        var thisMonth = new DateOnly(Clock.Today.Year, Clock.Today.Month, 1);
        if (from <= thisMonth)
            return BadRequest(new { message = "New rates can start from next month at the earliest, so bills already raised don't change." });
        if (from > thisMonth.AddMonths(12)) return BadRequest(new { message = "New rates can start at most 12 months ahead." });

        var slabs = input.Model == TransportModels.DistanceSlab ? input.Slabs ?? [] : [];
        if (input.Model == TransportModels.DistanceSlab)
        {
            if (TransportPricing.ValidateSlabs(slabs.Select(s => (s.FromKm, s.ToKm, s.MonthlyAmount)).ToList()) is { } error)
                return BadRequest(new { message = error });
            var missing = await MissingDistance(from, ct);
            if (missing.Count > 0)
                return BadRequest(new
                {
                    message = $"{missing.Count} student(s) on transport have no distance yet. Add their km first: " +
                              string.Join(", ", missing.Take(5).Select(m => m.Name)) + (missing.Count > 5 ? "…" : "") + "."
                });
        }

        var byName = await audit.UserNameAsync(ct);
        var existing = await db.TransportFeePlans.Include(p => p.Slabs).FirstOrDefaultAsync(p => p.EffectiveFrom == from, ct);
        if (existing is not null) db.TransportFeePlans.Remove(existing);
        await db.SaveChangesAsync(ct);

        var plan = new TransportFeePlan
        {
            TenantId = tenantId, Model = input.Model, EffectiveFrom = from, ByUserId = current.UserId, ByName = byName,
            Slabs = slabs.OrderBy(s => s.FromKm)
                .Select(s => new TransportSlab { FromKm = s.FromKm, ToKm = s.ToKm, MonthlyAmount = s.MonthlyAmount }).ToList()
        };
        db.TransportFeePlans.Add(plan);
        await audit.AddAsync(AuditActions.TransportPlanChanged, "Settings", null,
            $"Transport fee from {from.ToString("MMM yyyy", En)}: " + (input.Model == TransportModels.Flat
                ? "flat, per class"
                : "by distance · " + string.Join(", ", plan.Slabs.Select(s =>
                    $"{TransportPricing.SlabLabel(s)} {Money.Inr(s.MonthlyAmount)}"))),
            null, null, ct);
        await db.SaveChangesAsync(ct);
        return await Load(ct);
    }

    /// <summary>DELETE /fees/transport/{id} — cancels a scheduled plan (one that hasn't started yet).</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Roles = "Owner")]
    public async Task<ActionResult<TransportSetupDto>> CancelScheduled(Guid id, CancellationToken ct)
    {
        var plan = await db.TransportFeePlans.Include(p => p.Slabs).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (plan is null) return NotFound(new { message = "That plan was already removed." });
        var thisMonth = new DateOnly(Clock.Today.Year, Clock.Today.Month, 1);
        if (plan.EffectiveFrom <= thisMonth) return BadRequest(new { message = "A plan already in use can't be removed. Schedule a new one instead." });
        db.TransportFeePlans.Remove(plan);
        await audit.AddAsync(AuditActions.TransportPlanChanged, "Settings", null,
            $"Cancelled the transport fee change planned from {plan.EffectiveFrom.ToString("MMM yyyy", En)}", null, null, ct);
        await db.SaveChangesAsync(ct);
        return await Load(ct);
    }

    // ---------- helpers ----------

    private Task<bool> IsSchoolAsync(CancellationToken ct) => db.Tenants.AnyAsync(t => t.InstitutionType == "School", ct);

    /// <summary>Students on transport in or after this month (still studying) with no km.</summary>
    private async Task<List<TransportRiderDto>> MissingDistance(DateOnly from, CancellationToken ct) =>
        await db.StudentTransports.AsNoTracking()
            .Where(t => t.Student.IsActive && (t.EndDate == null || t.EndDate >= from) && t.DistanceKm == null)
            .OrderBy(t => t.Student.Name)
            .Select(t => new TransportRiderDto(t.StudentId.ToString(), t.Student.Name, t.Student.Batch.Name))
            .ToListAsync(ct);

    private async Task<TransportSetupDto> Load(CancellationToken ct)
    {
        var head = await db.FeeHeads.AsNoTracking().FirstOrDefaultAsync(h => h.IsTransport && !h.IsDeleted && h.Kind == null, ct);
        var plans = await db.TransportFeePlans.AsNoTracking().Include(p => p.Slabs).OrderByDescending(p => p.EffectiveFrom).ToListAsync(ct);
        var thisMonth = new DateOnly(Clock.Today.Year, Clock.Today.Month, 1);
        var current = TransportPricing.PlanFor(plans, thisMonth);
        var scheduled = plans.Where(p => p.EffectiveFrom > thisMonth).MinBy(p => p.EffectiveFrom);
        var today = Clock.Today;
        var riders = await db.StudentTransports.CountAsync(t => t.Student.IsActive && (t.EndDate == null || t.EndDate >= today), ct);

        TransportPlanDto Dto(TransportFeePlan p, string status) => new(
            p.Id.ToString(), p.Model, p.EffectiveFrom.ToString("yyyy-MM", En),
            p.Slabs.OrderBy(s => s.FromKm).Select(s => new TransportSlabDto(s.FromKm, s.ToKm, s.MonthlyAmount)).ToList(),
            p.ByName, status);

        return new TransportSetupDto(
            head?.Id.ToString(), head?.Name,
            current is null ? null : Dto(current, "Current"),
            scheduled is null ? null : Dto(scheduled, "Scheduled"),
            plans.Where(p => p.EffectiveFrom < (current?.EffectiveFrom ?? thisMonth)).Select(p => Dto(p, "Past")).ToList(),
            riders,
            await MissingDistance(thisMonth, ct));
    }
}

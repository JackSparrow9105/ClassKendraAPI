using System.Globalization;
using ClassKendraAPI.Data.Entities;

namespace ClassKendraAPI.Features.Fees;

/// <summary>One month's transport bill for one student, before discounts.</summary>
/// <param name="Days">Null = the whole month. Otherwise the days billed (transport started mid-month).</param>
public record TransportCharge(DateOnly Month, int Gross, decimal? Km, string? Slab, byte? Days, BillPeriod Period);

/// <summary>
/// How a transport bill is priced (the transport fee is always monthly):
///
///  - A month counts if the student is on transport on any day of it (see StudentTransport periods).
///  - The month transport starts: only the days from the start date to the month end, at
///    monthly rate × days ÷ days in that month (rounded to the rupee). That part-month bill is raised with the next
///    month's bills. A start on the 1st is a whole month. Every later month is charged in full, including the month
///    transport stops.
///  - The rate comes from the school's transport fee plan in force that month (latest EffectiveFrom on or before it):
///      Flat          the class amount from fee setup (as before)
///      DistanceSlab  the slab holding the student's km: FromKm up to (not including) ToKm; ToKm null = "and above"
///  - Bills already raised are never re-priced here.
/// </summary>
public static class TransportPricing
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>The plan in force in this month (plans in any order). Null = none yet (priced as Flat).</summary>
    public static TransportFeePlan? PlanFor(IEnumerable<TransportFeePlan> plans, DateOnly month)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        return plans.Where(p => p.EffectiveFrom <= first).MaxBy(p => p.EffectiveFrom);
    }

    public static TransportSlab? SlabFor(TransportFeePlan plan, decimal km) =>
        plan.Slabs.Where(s => km >= s.FromKm && (s.ToKm is null || km < s.ToKm)).MinBy(s => s.FromKm);

    public static string Km(decimal km) => km.ToString("0.#", En);

    public static string SlabLabel(TransportSlab s) =>
        s.ToKm is decimal to ? $"{Km(s.FromKm)}–{Km(to)} km" : $"{Km(s.FromKm)}+ km";

    /// <summary>
    /// Is the student on transport in this month? Returns the period that prices it (the one running on the 1st,
    /// otherwise the first one to start in the month) and the days to bill (null = the whole month).
    /// </summary>
    public static (StudentTransport Period, int? Days)? UsageIn(IEnumerable<StudentTransport> periods, DateOnly month)
    {
        var start = new DateOnly(month.Year, month.Month, 1);
        var end = start.AddMonths(1).AddDays(-1);
        var touching = periods.Where(p => p.StartDate <= end && (p.EndDate is null || p.EndDate >= start))
            .OrderBy(p => p.StartDate).ToList();
        if (touching.Count == 0) return null;
        var first = touching[0];
        return first.StartDate <= start ? (first, null) : (first, end.Day - first.StartDate.Day + 1);
    }

    /// <summary>
    /// The transport bill for this month, or null when there is nothing to bill (not on transport, no rate for
    /// their class, or no km / no matching slab under a distance plan).
    /// </summary>
    public static TransportCharge? Price(IEnumerable<StudentTransport> periods, IEnumerable<TransportFeePlan> plans,
                                         int flatAmount, DateOnly month)
    {
        var start = new DateOnly(month.Year, month.Month, 1);
        if (UsageIn(periods, start) is not var (period, days)) return null;

        var plan = PlanFor(plans, start);
        int rate;
        decimal? km = null;
        string? slabLabel = null;
        if (plan?.Model == TransportModels.DistanceSlab)
        {
            if (period.DistanceKm is not decimal d) return null;
            var slab = SlabFor(plan, d);
            if (slab is null) return null;
            rate = slab.MonthlyAmount;
            km = d;
            slabLabel = SlabLabel(slab);
        }
        else
        {
            rate = flatAmount;
        }
        if (rate <= 0) return null;

        var daysInMonth = DateTime.DaysInMonth(start.Year, start.Month);
        var gross = days is int n
            ? (int)Math.Round(rate * (decimal)n / daysInMonth, MidpointRounding.AwayFromZero)
            : rate;
        if (gross <= 0) return null;

        var label = start.ToString("MMM yyyy", En);
        if (days is int part)
            label += $" · {daysInMonth - part + 1}–{daysInMonth} {start.ToString("MMM", En)}";
        if (slabLabel is not null) label += $" · {slabLabel}";

        return new TransportCharge(start, gross, km, slabLabel, days is int b ? (byte)b : null,
            new BillPeriod(start.ToString("yyyy-MM", En), label));
    }

    /// <summary>
    /// Checks a distance plan's slabs: they start at 0 km, each starts where the one before ends, only the last is
    /// open-ended ("and above"), amounts above zero. Null = fine, otherwise the message for the owner.
    /// </summary>
    public static string? ValidateSlabs(IReadOnlyList<(decimal FromKm, decimal? ToKm, int Amount)> slabs)
    {
        if (slabs.Count == 0) return "Add at least one distance slab.";
        if (slabs.Count > 10) return "Use at most 10 distance slabs.";
        var ordered = slabs.OrderBy(s => s.FromKm).ToList();
        if (ordered[0].FromKm != 0) return "The first slab must start at 0 km.";
        for (var i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            if (s.FromKm < 0 || s.FromKm > 999 || s.ToKm > 999) return "Distances must be between 0 and 999 km.";
            if (decimal.Round(s.FromKm, 1) != s.FromKm || (s.ToKm is decimal t && decimal.Round(t, 1) != t))
                return "Use at most one decimal place for km (e.g. 2.5).";
            if (s.Amount <= 0 || s.Amount > 1_000_000) return "Enter a monthly amount above ₹0 for every slab.";
            var last = i == ordered.Count - 1;
            if (!last && s.ToKm is null) return "Only the last slab can be \"and above\".";
            if (last && s.ToKm is not null) return $"The last slab must be \"{Km(s.FromKm)} km and above\" so no student is left out.";
            if (s.ToKm is decimal to && to <= s.FromKm) return $"The slab from {Km(s.FromKm)} km must end after it starts.";
            if (!last && ordered[i + 1].FromKm != s.ToKm)
                return ordered[i + 1].FromKm > s.ToKm
                    ? $"There is a gap between {Km(s.ToKm!.Value)} km and {Km(ordered[i + 1].FromKm)} km."
                    : $"The slabs from {Km(s.FromKm)} km and {Km(ordered[i + 1].FromKm)} km overlap.";
        }
        return null;
    }
}

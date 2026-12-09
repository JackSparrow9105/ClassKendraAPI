namespace ClassKendraAPI.Data.Entities;

// Our additions to generated entities (Database/2026-12-10-transport-fees.sql).
// Kept in a separate file so "Reverse Engineer" doesn't overwrite them.

public partial class FeeHead
{
    /// <summary>The school's transport fee: at most one per centre, always optional and monthly,
    /// priced by the centre's transport fee plan (Flat per class, or distance slabs).</summary>
    public bool IsTransport { get; set; }
}

public partial class FeeDue
{
    /// <summary>Transport bills under a distance plan: the student's distance this bill was priced on.</summary>
    public decimal? TransportKm { get; set; }

    /// <summary>Transport bills under a distance plan: the slab used, e.g. "3–7 km".</summary>
    public string? TransportSlab { get; set; }

    /// <summary>Transport bills for part of a month (the month transport started mid-month): days billed.</summary>
    public byte? TransportDays { get; set; }
}

public partial class Student
{
    public virtual ICollection<StudentTransport> Transports { get; set; } = new List<StudentTransport>();
}

public static class TransportModels
{
    public const string Flat = "Flat";
    public const string DistanceSlab = "DistanceSlab";
    public static readonly string[] All = [Flat, DistanceSlab];
}

/// <summary>
/// How transport is priced from EffectiveFrom (the 1st of a month) on. The plan for a month is the latest one
/// whose EffectiveFrom is on or before it, so one model applies to the whole school in any month.
/// </summary>
public class TransportFeePlan
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    /// <summary>Flat (per-class amounts from fee setup) or DistanceSlab (the slabs below).</summary>
    public string Model { get; set; } = TransportModels.Flat;
    public DateOnly EffectiveFrom { get; set; }
    public Guid? ByUserId { get; set; }
    public string ByName { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public virtual ICollection<TransportSlab> Slabs { get; set; } = new List<TransportSlab>();
}

/// <summary>One distance slab: FromKm up to (not including) ToKm; ToKm null = "and above". ₹ per month.</summary>
public class TransportSlab
{
    public Guid Id { get; set; }
    public Guid PlanId { get; set; }
    public decimal FromKm { get; set; }
    public decimal? ToKm { get; set; }
    public int MonthlyAmount { get; set; }

    public virtual TransportFeePlan Plan { get; set; } = null!;
}

/// <summary>A stretch of time a student used school transport, and how far they live (km).</summary>
public class StudentTransport
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StudentId { get; set; }
    public DateOnly StartDate { get; set; }
    /// <summary>Last day on transport. Null = still using it.</summary>
    public DateOnly? EndDate { get; set; }
    /// <summary>Required while the school prices transport by distance.</summary>
    public decimal? DistanceKm { get; set; }
    public Guid? ByUserId { get; set; }
    public string ByName { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public virtual Student Student { get; set; } = null!;
}

/// <summary>A fee the sibling discount applies to. No rows for a centre = every fee.</summary>
public class SiblingDiscountFeeHead
{
    public Guid TenantId { get; set; }
    public Guid FeeHeadId { get; set; }
}

using ClassKendraAPI.Data;
using ClassKendraAPI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Fees;

/// <summary>
/// A family = students of this centre with the same parent phone number.
/// Used for one WhatsApp reminder per family, paying for several children at once, the parent pay page
/// showing every child, and the sibling discount.
///
/// Sibling discount: the child who joined first (then the one added first) pays full fees; every other
/// child still studying here gets the centre's sibling discount. A student who already has a manual
/// "Sibling" discount doesn't get the automatic one as well.
/// </summary>
public class FamilyService(ClassKendraContext db)
{
    public const string SiblingReason = "Sibling";

    /// <summary>Students who get the automatic sibling discount, among the families of these phone numbers.</summary>
    public async Task<HashSet<Guid>> SiblingsWithDiscountAsync(IReadOnlyCollection<string> phones, CancellationToken ct)
    {
        if (phones.Count == 0) return [];
        var rows = await db.Students.AsNoTracking()
            .Where(s => s.IsActive && phones.Contains(s.ParentPhone))
            .Select(s => new { s.Id, s.ParentPhone, s.JoinedOn, s.CreatedAt })
            .ToListAsync(ct);
        return rows.GroupBy(s => s.ParentPhone)
            .SelectMany(g => g.OrderBy(s => s.JoinedOn).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id).Skip(1))
            .Select(s => s.Id)
            .ToHashSet();
    }

    /// <summary>Does the centre give a sibling discount at all?</summary>
    public static bool GivesSiblingDiscount(FeeSetting? s) =>
        s is not null && s.SiblingDiscountValue > 0 && s.SiblingDiscountType is "Percent" or "Amount";

    /// <summary>
    /// The centre's sibling discount as concessions (one per fee it applies to, or one for every fee),
    /// or null when the centre doesn't give one. The fees come from SiblingDiscountFeeHeads.
    /// </summary>
    public async Task<List<StudentConcession>?> SiblingConcessionsAsync(FeeSetting? s, CancellationToken ct)
    {
        if (!GivesSiblingDiscount(s)) return null;
        var heads = await db.SiblingDiscountFeeHeads.AsNoTracking().Select(x => x.FeeHeadId).ToListAsync(ct);
        return SiblingConcessions(s, heads);
    }

    /// <summary>Same as SiblingConcessionsAsync, with the fees already loaded (empty = every fee).</summary>
    public static List<StudentConcession>? SiblingConcessions(FeeSetting? s, IReadOnlyCollection<Guid> headIds)
    {
        if (!GivesSiblingDiscount(s)) return null;
        StudentConcession Make(Guid? headId) => new()
        {
            Reason = SiblingReason,
            Note = "Automatic sibling discount",
            Kind = s!.SiblingDiscountType,
            Value = s.SiblingDiscountType == "Percent" ? Math.Min(100, s.SiblingDiscountValue) : s.SiblingDiscountValue,
            FeeHeadId = headId
        };
        return headIds.Count == 0 ? [Make(null)] : headIds.Distinct().Select(h => Make(h)).ToList();
    }

    /// <summary>
    /// The concessions to price a student's bills with: their own, plus the automatic sibling discount when it applies
    /// (and they don't already have a manual "Sibling" discount).
    /// </summary>
    public static IEnumerable<StudentConcession> WithSibling(IEnumerable<StudentConcession> own, bool isSibling, IReadOnlyList<StudentConcession>? sibling)
    {
        var list = own.ToList();
        if (isSibling && sibling is { Count: > 0 } && list.All(c => c.Reason != SiblingReason)) list.AddRange(sibling);
        return list;
    }

    /// <summary>Brothers and sisters of this student (same phone), not the student: still studying, or left but still owing.</summary>
    public async Task<List<Student>> SiblingsOfAsync(Student s, CancellationToken ct) =>
        await db.Students.AsNoTracking()
            .Include(x => x.Batch)
            .Where(x => x.ParentPhone == s.ParentPhone && x.Id != s.Id
                        && (x.IsActive || x.FeeDues.Any(d => d.Status == DueStatus.Pending || d.Status == DueStatus.Partial)))
            .OrderBy(x => x.JoinedOn).ThenBy(x => x.Name)
            .ToListAsync(ct);

    /// <summary>"Aarav", "Aarav & Diya", "Aarav, Diya & Kabir" — for one family WhatsApp message.</summary>
    public static string Names(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " & " + names[^1]
    };
}

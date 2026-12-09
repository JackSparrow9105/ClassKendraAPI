using ClassKendraAPI.Common;
using ClassKendraAPI.Data;
using ClassKendraAPI.Data.Entities;
using ClassKendraAPI.Features.Activity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Features.Batches;

/// <param name="Section">"A", "B"…</param>
/// <param name="Name">The group's name, e.g. "Class 1 · A" (the app builds it the same way as for a new class).</param>
public record NewSection(string Section, string Name);

/// <param name="Sections">The sections the class is split into, at least one.</param>
/// <param name="Assignments">studentId → section, for EVERY student now in the class. The school chooses; nothing is guessed.</param>
public record SplitSectionsInput(List<NewSection> Sections, Dictionary<string, string>? Assignments);

public record SplitSectionsResult(List<BatchDto> Batches, int Moved);

/// <summary>
/// Adding sections to a class that had none ("Class 1" → "Class 1 · A" and "Class 1 · B").
/// The first section keeps the class itself, so its fee and attendance history stay where they are;
/// the other sections are new groups with the same fee amounts and teachers. Each student goes to the
/// section the school picked for them.
/// </summary>
[ApiController]
[Route("api/v1/batches")]
[Authorize]
public class BatchSectionsController(ClassKendraContext db, CurrentUser current, AuditService audit) : ControllerBase
{
    private static readonly string[] Allowed = ["A", "B", "C", "D", "E", "F"];

    /// <summary>POST /batches/{id}/sections { sections: [{section, name}], assignments: { studentId: section } }</summary>
    [HttpPost("{id:guid}/sections")]
    [Authorize(Roles = "Owner,Staff")]
    public async Task<ActionResult<SplitSectionsResult>> Split(Guid id, SplitSectionsInput input, CancellationToken ct)
    {
        if (current.TenantId is not Guid tenantId)
            return BadRequest(new { message = "Set up your centre first." });

        var batch = await db.Batches.Include(b => b.Users).FirstOrDefaultAsync(b => b.Id == id, ct);
        if (batch is null) return NotFound(new { message = "That class no longer exists." });
        if (batch.ClassName is null) return BadRequest(new { message = "Only school classes have sections." });
        if (batch.Section is not null) return BadRequest(new { message = $"{batch.Name} already has a section. Add the new sections as a new class." });

        var sections = (input.Sections ?? [])
            .Select(s => new NewSection((s.Section ?? "").Trim().ToUpperInvariant(), (s.Name ?? "").Trim()))
            .ToList();
        if (sections.Count == 0) return BadRequest(new { message = "Pick at least one section." });
        if (sections.Any(s => !Allowed.Contains(s.Section) || s.Name.Length == 0 || s.Name.Length > 60))
            return BadRequest(new { message = "Pick sections A to F." });
        if (sections.Select(s => s.Section).Distinct().Count() != sections.Count)
            return BadRequest(new { message = "A section is listed twice." });
        sections = sections.OrderBy(s => s.Section).ToList();

        var names = sections.Select(s => s.Name).ToList();
        var taken = await db.Batches.Where(b => b.Id != id && names.Contains(b.Name)).Select(b => b.Name).FirstOrDefaultAsync(ct);
        if (taken is not null) return BadRequest(new { message = $"{taken} already exists." });

        // Every student now in the class needs a section the school picked.
        var students = await db.Students.Where(s => s.BatchId == id && s.IsActive).ToListAsync(ct);
        var picks = new Dictionary<Guid, string>();
        foreach (var (key, value) in input.Assignments ?? [])
            if (Guid.TryParse(key, out var sid)) picks[sid] = (value ?? "").Trim().ToUpperInvariant();
        var missing = students.Count(s => !picks.TryGetValue(s.Id, out var sec) || sections.All(x => x.Section != sec));
        if (missing > 0)
            return BadRequest(new { message = missing == 1 ? "Pick a section for every student (1 left)." : $"Pick a section for every student ({missing} left)." });

        var oldName = batch.Name;
        var amounts = await db.Set<FeeHeadAmount>().AsNoTracking().Where(a => a.BatchId == id).ToListAsync(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // The first section keeps the class (and its history).
        var first = sections[0];
        batch.Section = first.Section;
        batch.Name = first.Name;
        var bySection = new Dictionary<string, Batch> { [first.Section] = batch };

        foreach (var s in sections.Skip(1))
        {
            var nb = new Batch
            {
                TenantId = tenantId,
                Name = s.Name,
                ClassName = batch.ClassName,
                Section = s.Section,
                Days = batch.Days,
                StartTime = batch.StartTime,
                EndTime = batch.EndTime,
                CreatedAt = DateTime.UtcNow,
            };
            foreach (var u in batch.Users) nb.Users.Add(u);   // same teachers
            db.Batches.Add(nb);
            foreach (var a in amounts)                          // same fees
                db.Set<FeeHeadAmount>().Add(new FeeHeadAmount { FeeHeadId = a.FeeHeadId, Batch = nb, Amount = a.Amount });
            bySection[s.Section] = nb;
        }
        await db.SaveChangesAsync(ct);

        var moved = 0;
        foreach (var st in students)
        {
            var target = bySection[picks[st.Id]];
            if (target.Id == batch.Id) continue;
            db.StudentBatchHistories.Add(new StudentBatchHistory
            { StudentId = st.Id, FromBatchId = batch.Id, ToBatchId = target.Id, ChangedAt = DateTime.UtcNow });
            st.BatchId = target.Id;
            st.UpdatedAt = DateTime.UtcNow;
            moved++;
        }

        var counts = string.Join(", ", sections.Select(s =>
            $"{s.Section}: {students.Count(st => picks[st.Id] == s.Section)}"));
        await audit.AddAsync(AuditActions.BatchChanged, "Batch", batch.Id,
            $"{oldName} split into sections {string.Join(", ", sections.Select(s => s.Section))} (students {counts})",
            null, null, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        // This month's bills stay as they are: every section has the same fee amounts.

        var result = bySection.Values.OrderBy(b => b.Section).Select(b => new BatchDto(
            b.Id.ToString(), b.Name, b.ClassName, b.Section, b.Days,
            b.StartTime?.ToString("HH:mm"), b.EndTime?.ToString("HH:mm"))).ToList();
        return new SplitSectionsResult(result, moved);
    }
}

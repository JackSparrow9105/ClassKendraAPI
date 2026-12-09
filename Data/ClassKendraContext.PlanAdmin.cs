using ClassKendraAPI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Data;

/// <summary>Mapping for plans activated on the Admin screen (Database/2026-12-11-plan-admin-renewals.sql).</summary>
public partial class ClassKendraContext
{
    private void ConfigurePlanAdmin(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Subscription>(entity =>
        {
            entity.Property(e => e.PaidVia).HasMaxLength(10).IsUnicode(false);
            entity.Property(e => e.Note).HasMaxLength(200);
        });
    }
}

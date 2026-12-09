using ClassKendraAPI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClassKendraAPI.Data;

/// <summary>Mapping for transport fee models and the sibling discount's fees (Database/2026-12-10-transport-fees.sql).</summary>
public partial class ClassKendraContext
{
    public virtual DbSet<TransportFeePlan> TransportFeePlans { get; set; }
    public virtual DbSet<TransportSlab> TransportSlabs { get; set; }
    public virtual DbSet<StudentTransport> StudentTransports { get; set; }
    public virtual DbSet<SiblingDiscountFeeHead> SiblingDiscountFeeHeads { get; set; }

    private void ConfigureTransport(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FeeHead>(entity =>
        {
            entity.Property(e => e.IsTransport);
        });

        modelBuilder.Entity<FeeDue>(entity =>
        {
            entity.Property(e => e.TransportKm).HasPrecision(5, 1);
            entity.Property(e => e.TransportSlab).HasMaxLength(30);
        });

        modelBuilder.Entity<TransportFeePlan>(entity =>
        {
            entity.ToTable("TransportFeePlans");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasDefaultValueSql("(newsequentialid())");
            entity.Property(e => e.Model).HasMaxLength(15).IsUnicode(false);
            entity.Property(e => e.ByName).HasMaxLength(100);
            entity.Property(e => e.CreatedAt).HasPrecision(0);
            entity.HasIndex(e => new { e.TenantId, e.EffectiveFrom }, "UX_TransportFeePlans_Tenant_From").IsUnique();
            entity.HasMany(e => e.Slabs).WithOne(s => s.Plan).HasForeignKey(s => s.PlanId).OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<TransportSlab>(entity =>
        {
            entity.ToTable("TransportSlabs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasDefaultValueSql("(newsequentialid())");
            entity.Property(e => e.FromKm).HasPrecision(5, 1);
            entity.Property(e => e.ToKm).HasPrecision(5, 1);
            entity.HasIndex(e => e.PlanId, "IX_TransportSlabs_Plan");
        });

        modelBuilder.Entity<StudentTransport>(entity =>
        {
            entity.ToTable("StudentTransport");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasDefaultValueSql("(newsequentialid())");
            entity.Property(e => e.DistanceKm).HasPrecision(5, 1);
            entity.Property(e => e.ByName).HasMaxLength(100);
            entity.Property(e => e.CreatedAt).HasPrecision(0);
            entity.HasIndex(e => new { e.StudentId, e.StartDate }, "IX_StudentTransport_Student");
            entity.HasOne(e => e.Student).WithMany(s => s.Transports).HasForeignKey(e => e.StudentId)
                .OnDelete(DeleteBehavior.ClientSetNull).HasConstraintName("FK_StudentTransport_Student");
            entity.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<SiblingDiscountFeeHead>(entity =>
        {
            entity.ToTable("SiblingDiscountFeeHeads");
            entity.HasKey(e => new { e.TenantId, e.FeeHeadId });
            entity.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });
    }
}

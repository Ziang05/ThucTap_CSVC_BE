using CSVC.Core.Accounts;
using CSVC.Core.Departments;
using CSVC.Core.DamageReports;
using CSVC.Core.Devices;
using CSVC.Core.RepairRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CSVC.Infrastructure.Persistence.Configurations;

public sealed class RepairRequestConfiguration : IEntityTypeConfiguration<RepairRequest>,
    IEntityTypeConfiguration<RepairRequestLine>, IEntityTypeConfiguration<RepairRequestAttempt>
{
    public void Configure(EntityTypeBuilder<RepairRequest> b)
    {
        b.ToTable("repair_requests");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Code).HasMaxLength(37);
        b.HasIndex(x => x.Code).IsUnique();
        b.Property(x => x.Title).HasMaxLength(200);
        b.Property(x => x.CloseReason).HasMaxLength(1000);
        b.HasOne<Department>().WithMany().HasForeignKey(x => x.DepartmentId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.ClosedById).OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<RepairRequestLine> b)
    {
        b.ToTable("repair_request_lines");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Description).HasMaxLength(1000);
        b.HasIndex(x => new { x.RequestId, x.DeviceId }).IsUnique();
        b.HasAlternateKey(x => new { x.Id, x.DeviceId });
        b.HasOne<RepairRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
    }

    public void Configure(EntityTypeBuilder<RepairRequestAttempt> b)
    {
        b.ToTable("repair_request_attempts");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasIndex(x => new { x.OrderId, x.DamageSessionId }).IsUnique();
        b.HasIndex(x => new { x.LineId, x.Number }).IsUnique();
        b.HasOne<RepairRequestLine>().WithMany().HasForeignKey(x => x.LineId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DeviceDamageSession>().WithMany().HasForeignKey(x => x.DamageSessionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.Order).WithMany(x => x.RepairRequestAttempts).HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
    }
}

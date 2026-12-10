using CSVC.Core.Accounts;
using CSVC.Core.ProcurementRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CSVC.Infrastructure.Persistence.Configurations;

public sealed class ProcurementRequestConfiguration : IEntityTypeConfiguration<ProcurementRequest>
{
    public void Configure(EntityTypeBuilder<ProcurementRequest> b)
    {
        b.ToTable("procurement_requests", t =>
        {
            t.HasCheckConstraint("ck_procurement_versions", "version > 0 AND source_version > 0");
            t.HasCheckConstraint("ck_request_assignment", "(assignee_account_id IS NULL AND assigned_by_account_id IS NULL AND assigned_at IS NULL) OR (assignee_account_id IS NOT NULL AND assigned_by_account_id IS NOT NULL AND assigned_at IS NOT NULL)");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.DisplayCode).HasMaxLength(32).IsRequired(); b.HasIndex(x => x.DisplayCode).IsUnique();
        b.Property(x => x.Source).HasMaxLength(32).IsRequired(); b.Property(x => x.ExternalCode).HasMaxLength(64).IsRequired();
        b.HasIndex(x => new { x.Source, x.ExternalCode }).IsUnique().HasFilter("parent_request_id IS NULL");
        b.Property(x => x.TaskGroupKey).HasMaxLength(200);
        b.HasMany(x => x.Tasks).WithOne(x => x.ParentRequest).HasForeignKey(x => x.ParentRequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.ParentRequestId, x.TaskGroupKey }).IsUnique();
        b.Property(x => x.RequestType).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
        b.Property(x => x.Title).HasMaxLength(200).IsRequired(); b.Property(x => x.RequestingDepartmentCode).HasMaxLength(32).IsRequired();
        b.Property(x => x.Contact).HasMaxLength(200); b.Property(x => x.ContractReference).HasMaxLength(100); b.Property(x => x.SupplierReference).HasMaxLength(100);
        b.Property(x => x.Notes).HasMaxLength(4000); b.Property(x => x.SourceStatus).HasMaxLength(64);
        b.Property(x => x.PendingSourcePayload).HasColumnType("jsonb"); b.Property(x => x.Version).IsConcurrencyToken();
        b.Property(x => x.WorkflowVersion).HasDefaultValue(1);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AssigneeAccountId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AssignedByAccountId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ServiceEvidenceJson).HasColumnType("jsonb");
        b.Property(x => x.AcceptanceDecision).HasMaxLength(16); b.Property(x => x.AcceptanceReason).HasMaxLength(1000);
        b.Property(x => x.AcceptanceScopeHash).HasMaxLength(64);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.ServiceRecordedByAccountId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.AcceptedByAccountId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.MappingIssue).HasMaxLength(1000); b.Property(x => x.Result).HasMaxLength(32); b.Property(x => x.ResultReason).HasMaxLength(1000);
        b.HasMany(x => x.Lines).WithOne().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.Status, x.ReceivedAt });
        ProcurementColumnNames.Apply(b.Metadata);
    }
}
public sealed class ProcurementRequestLineConfiguration : IEntityTypeConfiguration<ProcurementRequestLine>
{
    public void Configure(EntityTypeBuilder<ProcurementRequestLine> b)
    {
        b.ToTable("procurement_request_lines", t => {
            t.HasCheckConstraint("ck_procurement_line_quantity", "quantity > 0");
            t.HasCheckConstraint("ck_procurement_stock_fulfillment", "stock_fulfillment_quantity >= 0 AND stock_fulfillment_quantity <= quantity");
        }); b.HasKey(x => x.Id); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.StockFulfillmentQuantity).HasPrecision(18, 3).HasDefaultValue(0m);
        b.HasOne<ProcurementRequestLine>().WithMany().HasForeignKey(x => x.SourceRequestLineId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.SourceRequestLineId).IsUnique().HasFilter("source_request_line_id IS NOT NULL");
        b.Property(x => x.SourceLineCode).HasMaxLength(64).IsRequired(); b.HasIndex(x => new { x.RequestId, x.SourceLineCode }).IsUnique();
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16); b.Property(x => x.Specialization).HasConversion<string>().HasMaxLength(16);
        b.Property(x => x.Description).HasMaxLength(1000).IsRequired(); b.Property(x => x.Quantity).HasPrecision(18, 3); b.Property(x => x.Unit).HasMaxLength(32).IsRequired();
        b.Property(x => x.CategoryCode).HasMaxLength(64); b.Property(x => x.DeviceCode).HasMaxLength(32); b.Property(x => x.DamageReportCode).HasMaxLength(64);
        ProcurementColumnNames.Apply(b.Metadata);
    }
}
public sealed class ProcurementRequestEventConfiguration : IEntityTypeConfiguration<ProcurementRequestEvent>
{
    public void Configure(EntityTypeBuilder<ProcurementRequestEvent> b)
    {
        b.ToTable("procurement_request_events"); b.HasKey(x => x.Id); b.Property(x => x.Id).ValueGeneratedNever();
        b.HasIndex(x => x.ExternalEventId).IsUnique().HasFilter("external_event_id IS NOT NULL");
        b.HasIndex(x => x.CommandId).IsUnique().HasFilter("command_id IS NOT NULL");
        b.HasIndex(x => new { x.RequestId, x.SourceVersion }).IsUnique().HasFilter("source_version IS NOT NULL");
        b.Property(x => x.Action).HasMaxLength(64).IsRequired(); b.Property(x => x.Outcome).HasMaxLength(64).IsRequired(); b.Property(x => x.Reason).HasMaxLength(1000);
        b.Property(x => x.PayloadHash).HasMaxLength(64); b.Property(x => x.Payload).HasColumnType("jsonb"); b.Property(x => x.Response).HasColumnType("jsonb");
        b.HasOne<ProcurementRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.ActorAccountId).OnDelete(DeleteBehavior.Restrict);
        ProcurementColumnNames.Apply(b.Metadata);
    }
}
public sealed class ProcurementDocumentLinkConfiguration : IEntityTypeConfiguration<ProcurementDocumentLink>
{
    public void Configure(EntityTypeBuilder<ProcurementDocumentLink> b)
    {
        b.ToTable("procurement_document_links"); b.HasKey(x => x.Id); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16); b.Property(x => x.DocumentCode).HasMaxLength(64).IsRequired(); b.Property(x => x.BindingsJson).HasColumnType("jsonb");
        b.HasIndex(x => new { x.Kind, x.DocumentCode, x.RequestId }).IsUnique(); b.HasIndex(x => x.RequestId);
        b.HasOne<ProcurementRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Account>().WithMany().HasForeignKey(x => x.LinkedByAccountId).OnDelete(DeleteBehavior.Restrict);
        ProcurementColumnNames.Apply(b.Metadata);
    }
}

public sealed class ProcurementStockReservationConfiguration : IEntityTypeConfiguration<ProcurementStockReservation>
{
    public void Configure(EntityTypeBuilder<ProcurementStockReservation> b)
    {
        b.ToTable("procurement_stock_reservations", t => {
            t.HasCheckConstraint("ck_procurement_reservation_kind", "(device_id IS NOT NULL AND material_id IS NULL AND quantity = 1) OR (device_id IS NULL AND material_id IS NOT NULL)");
            t.HasCheckConstraint("ck_procurement_reservation_quantity", "quantity > 0 AND consumed_quantity >= 0 AND consumed_quantity <= quantity");
        });
        b.HasKey(x => x.Id); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Quantity).HasPrecision(18, 3); b.Property(x => x.ConsumedQuantity).HasPrecision(18, 3);
        b.HasOne<ProcurementRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ProcurementRequestLine>().WithMany().HasForeignKey(x => x.RequestLineId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<CSVC.Core.Devices.Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<CSVC.Core.Materials.MaterialItem>().WithMany().HasForeignKey(x => x.MaterialId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.DeviceId).IsUnique().HasFilter("device_id IS NOT NULL AND consumed_quantity = 0");
        b.HasIndex(x => new { x.RequestLineId, x.MaterialId }).IsUnique().HasFilter("material_id IS NOT NULL");
        ProcurementColumnNames.Apply(b.Metadata);
    }
}

internal static class ProcurementColumnNames
{
    public static void Apply(Microsoft.EntityFrameworkCore.Metadata.IMutableEntityType entity)
    {
        foreach (var property in entity.GetProperties())
            property.SetColumnName(System.Text.RegularExpressions.Regex.Replace(property.Name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant());
    }
}

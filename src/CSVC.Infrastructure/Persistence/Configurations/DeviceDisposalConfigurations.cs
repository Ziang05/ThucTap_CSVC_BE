using CSVC.Core.Accounts;
using CSVC.Core.Areas;
using CSVC.Core.DamageReports;
using CSVC.Core.Departments;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CSVC.Infrastructure.Persistence.Configurations;

public sealed class DeviceDisposalConfiguration : IEntityTypeConfiguration<DeviceDisposal>
{
    public void Configure(EntityTypeBuilder<DeviceDisposal> builder)
    {
        builder.ToTable("device_disposals", table =>
        {
            table.HasCheckConstraint("ck_device_disposals_status",
                "status IN ('Draft', 'PendingApproval', 'Cancelled', 'Rejected', 'Approved', 'PartiallyProcessed', 'Completed')");
            table.HasCheckConstraint("ck_device_disposals_text",
                "btrim(disposal_code) <> '' AND (reason IS NULL OR btrim(reason) <> '') AND (notes IS NULL OR btrim(notes) <> '') AND (status IN ('Draft', 'Cancelled') OR reason IS NOT NULL)");
            table.HasCheckConstraint("ck_device_disposals_progress", """
                version >= 1 AND submission_no >= 0 AND updated_at >= created_at
                AND ((submission_no = 0 AND submitted_at IS NULL AND status IN ('Draft', 'Cancelled'))
                  OR (submission_no > 0 AND submitted_at IS NOT NULL AND submitted_at BETWEEN created_at AND updated_at))
                """);
            table.HasCheckConstraint("ck_device_disposals_approval", """
                (status IN ('Approved', 'PartiallyProcessed', 'Completed')
                    AND approved_by_account_id IS NOT NULL AND approved_at IS NOT NULL
                    AND approved_at BETWEEN submitted_at AND updated_at
                    AND decision_reference IS NOT NULL AND btrim(decision_reference) <> '')
                OR (status NOT IN ('Approved', 'PartiallyProcessed', 'Completed')
                    AND approved_by_account_id IS NULL AND approved_at IS NULL AND decision_reference IS NULL)
                """);
            table.HasCheckConstraint("ck_device_disposals_completion", """
                (status = 'Completed' AND completed_at IS NOT NULL AND completed_at BETWEEN approved_at AND updated_at)
                OR (status <> 'Completed' AND completed_at IS NULL)
                """);
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.DisposalCode).HasColumnName("disposal_code").HasMaxLength(32);
        builder.HasIndex(x => x.DisposalCode).IsUnique().HasDatabaseName("uq_device_disposals_code");
        builder.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(24);
        builder.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
        builder.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(1000);
        builder.Property(x => x.Notes).HasColumnName("notes").HasMaxLength(2000);
        builder.Property(x => x.CreatedByAccountId).HasColumnName("created_by_account_id");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at");
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        builder.Property(x => x.SubmittedAt).HasColumnName("submitted_at");
        builder.Property(x => x.SubmissionNo).HasColumnName("submission_no");
        builder.Property(x => x.ApprovedByAccountId).HasColumnName("approved_by_account_id");
        builder.Property(x => x.ApprovedAt).HasColumnName("approved_at");
        builder.Property(x => x.DecisionReference).HasColumnName("decision_reference").HasMaxLength(100);
        builder.Property(x => x.CompletedAt).HasColumnName("completed_at");
        builder.HasOne<Account>().WithMany().HasForeignKey(x => x.CreatedByAccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Account>().WithMany().HasForeignKey(x => x.ApprovedByAccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.Status, x.CreatedAt, x.Id }).IsDescending(false, true, false);
        builder.HasIndex(x => new { x.CreatedByAccountId, x.CreatedAt, x.Id }).IsDescending(false, true, false);
    }
}

public sealed class DeviceDisposalItemConfiguration : IEntityTypeConfiguration<DeviceDisposalItem>
{
    public void Configure(EntityTypeBuilder<DeviceDisposalItem> builder)
    {
        builder.ToTable("device_disposal_items", table =>
        {
            table.HasCheckConstraint("ck_device_disposal_items_line", "line_no BETWEEN 1 AND 200");
            table.HasCheckConstraint("ck_device_disposal_items_snapshot", """
                btrim(device_code_snapshot) <> '' AND btrim(device_name_snapshot) <> ''
                AND btrim(department_code_snapshot) <> '' AND condition_snapshot IN ('Good', 'Damaged', 'Missing')
                AND ((area_id_snapshot IS NULL AND area_code_snapshot IS NULL)
                  OR (area_id_snapshot IS NOT NULL AND area_code_snapshot IS NOT NULL AND btrim(area_code_snapshot) <> ''))
                """);
            table.HasCheckConstraint("ck_device_disposal_items_result", """
                (result_notes IS NULL OR btrim(result_notes) <> '') AND (
                  (result_status = 'Pending' AND result_event_id IS NULL AND recorded_at IS NULL
                    AND recorded_by_account_id IS NULL AND performed_at IS NULL AND evidence_reference IS NULL
                    AND result_reason IS NULL AND result_notes IS NULL AND closed_damage_session_id IS NULL)
                  OR (result_event_id IS NOT NULL AND recorded_at IS NOT NULL AND recorded_by_account_id IS NOT NULL AND (
                    (result_status = 'Disposed' AND performed_at IS NOT NULL AND performed_at <= recorded_at
                      AND evidence_reference IS NOT NULL AND btrim(evidence_reference) <> '' AND result_reason IS NULL)
                    OR (result_status = 'NotPerformed' AND performed_at IS NULL AND evidence_reference IS NULL
                      AND result_reason IS NOT NULL AND btrim(result_reason) <> '' AND closed_damage_session_id IS NULL)
                  ))
                )
                """);
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.DisposalId).HasColumnName("disposal_id");
        builder.Property(x => x.DeviceId).HasColumnName("device_id");
        builder.Property(x => x.LineNo).HasColumnName("line_no");
        builder.Property(x => x.DeviceCodeSnapshot).HasColumnName("device_code_snapshot").HasMaxLength(32);
        builder.Property(x => x.DeviceNameSnapshot).HasColumnName("device_name_snapshot").HasMaxLength(200);
        builder.Property(x => x.DepartmentIdSnapshot).HasColumnName("department_id_snapshot");
        builder.Property(x => x.DepartmentCodeSnapshot).HasColumnName("department_code_snapshot").HasMaxLength(32);
        builder.Property(x => x.AreaIdSnapshot).HasColumnName("area_id_snapshot");
        builder.Property(x => x.AreaCodeSnapshot).HasColumnName("area_code_snapshot").HasMaxLength(32);
        builder.Property(x => x.ConditionSnapshot).HasColumnName("condition_snapshot").HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.ResultStatus).HasColumnName("result_status").HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.ResultEventId).HasColumnName("result_event_id");
        builder.Property(x => x.RecordedAt).HasColumnName("recorded_at");
        builder.Property(x => x.RecordedByAccountId).HasColumnName("recorded_by_account_id");
        builder.Property(x => x.PerformedAt).HasColumnName("performed_at");
        builder.Property(x => x.EvidenceReference).HasColumnName("evidence_reference").HasMaxLength(100);
        builder.Property(x => x.ResultReason).HasColumnName("result_reason").HasMaxLength(1000);
        builder.Property(x => x.ResultNotes).HasColumnName("result_notes").HasMaxLength(2000);
        builder.Property(x => x.ClosedDamageSessionId).HasColumnName("closed_damage_session_id");
        builder.HasIndex(x => new { x.DisposalId, x.DeviceId }).IsUnique();
        builder.HasIndex(x => new { x.DisposalId, x.LineNo }).IsUnique();
        builder.HasIndex(x => new { x.DeviceId, x.DisposalId });
        builder.HasIndex(x => x.DeviceId).IsUnique().HasFilter("result_status = 'Disposed'")
            .HasDatabaseName("uq_device_disposal_items_disposed_device");
        builder.HasIndex(x => x.ClosedDamageSessionId).IsUnique().HasFilter("closed_damage_session_id IS NOT NULL");
        builder.HasOne<DeviceDisposal>().WithMany(x => x.Items).HasForeignKey(x => x.DisposalId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Department>().WithMany().HasForeignKey(x => x.DepartmentIdSnapshot).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Area>().WithMany().HasForeignKey(x => x.AreaIdSnapshot).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<DeviceDisposalEvent>().WithMany().HasForeignKey(x => new { x.DisposalId, x.ResultEventId })
            .HasPrincipalKey(x => new { x.DisposalId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Account>().WithMany().HasForeignKey(x => x.RecordedByAccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<DeviceDamageSession>().WithMany().HasForeignKey(x => x.ClosedDamageSessionId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class DeviceDisposalEventConfiguration : IEntityTypeConfiguration<DeviceDisposalEvent>
{
    public void Configure(EntityTypeBuilder<DeviceDisposalEvent> builder)
    {
        builder.ToTable("device_disposal_events", table =>
        {
            const string statuses = "('Draft', 'PendingApproval', 'Cancelled', 'Rejected', 'Approved', 'PartiallyProcessed', 'Completed')";
            table.HasCheckConstraint("ck_device_disposal_events_status", $"(from_status IS NULL OR from_status IN {statuses}) AND to_status IN {statuses}");
            table.HasCheckConstraint("ck_device_disposal_events_action",
                "action IN ('Created', 'DraftSaved', 'Submitted', 'Returned', 'Rejected', 'Approved', 'Cancelled', 'ResultsRecorded', 'Withdrawn')");
            table.HasCheckConstraint("ck_device_disposal_events_request",
                "request_id <> '00000000-0000-0000-0000-000000000000' AND request_hash ~ '^[0-9a-fA-F]{64}$'");
            table.HasCheckConstraint("ck_device_disposal_events_payload", """
                version_after >= 1 AND submission_no >= 0
                AND (reason IS NULL OR btrim(reason) <> '')
                AND (action NOT IN ('Returned', 'Rejected') OR reason IS NOT NULL)
                AND jsonb_typeof(after_data) = 'object'
                AND ((action = 'Created' AND before_data IS NULL AND from_status IS NULL AND version_after = 1
                  AND submission_no = 0 AND to_status = 'Draft')
                  OR (action <> 'Created' AND before_data IS NOT NULL AND jsonb_typeof(before_data) = 'object'
                    AND from_status IS NOT NULL AND version_after > 1))
                """);
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.DisposalId).HasColumnName("disposal_id");
        builder.Property(x => x.RequestId).HasColumnName("request_id");
        builder.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64);
        builder.Property(x => x.Action).HasColumnName("action").HasConversion<string>().HasMaxLength(24);
        builder.Property(x => x.ActorAccountId).HasColumnName("actor_account_id");
        builder.Property(x => x.OccurredAt).HasColumnName("occurred_at");
        builder.Property(x => x.FromStatus).HasColumnName("from_status").HasConversion<string>().HasMaxLength(24);
        builder.Property(x => x.ToStatus).HasColumnName("to_status").HasConversion<string>().HasMaxLength(24);
        builder.Property(x => x.VersionAfter).HasColumnName("version_after");
        builder.Property(x => x.SubmissionNo).HasColumnName("submission_no");
        builder.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(1000);
        builder.Property(x => x.BeforeData).HasColumnName("before_data").HasColumnType("jsonb");
        builder.Property(x => x.AfterData).HasColumnName("after_data").HasColumnType("jsonb");
        builder.HasIndex(x => x.RequestId).IsUnique().HasDatabaseName("uq_device_disposal_events_request_id");
        builder.HasIndex(x => new { x.DisposalId, x.VersionAfter }).IsUnique().IsDescending(false, true);
        builder.HasOne<DeviceDisposal>().WithMany().HasForeignKey(x => x.DisposalId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Account>().WithMany().HasForeignKey(x => x.ActorAccountId).OnDelete(DeleteBehavior.Restrict);
    }
}

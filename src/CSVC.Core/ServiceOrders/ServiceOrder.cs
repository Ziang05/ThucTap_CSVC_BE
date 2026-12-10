using CSVC.Core.Devices;
using CSVC.Core.Suppliers;

namespace CSVC.Core.ServiceOrders;

public enum ServiceOrderType { Maintenance, Repair }
public enum ServiceWorkflowStatus { PendingApproval, InProgress, Completed, Canceled, Created }
public enum ExecutionMethod { OnSite, External }
public enum ServiceItemStatus { InProgress, NotExecuted, Completed, Failed }
public enum ExportResult { Success, Failed }

public sealed class ServiceOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ServiceOrderType OrderType { get; set; }
    public required string DisplayCode { get; set; }
    public Guid CreateRequestId { get; set; }
    public required string CreateRequestHash { get; set; }
    public ServiceWorkflowStatus Status { get; set; }
    public bool IsPrivate { get; set; }
    public Guid CreatedByAccountId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? ApprovedByAccountId { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public Guid? ApprovalRequestId { get; set; }
    public Guid? CanceledByAccountId { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public Guid? CancelRequestId { get; set; }
    public string? CancelReason { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Notes { get; set; }
    public string? SpecializedHandlingReason { get; set; }
    public Guid? SourceRequestId { get; set; }
    public CSVC.Core.ProcurementRequests.ProcurementRequest? SourceRequest { get; set; }
    public string? SourceRequestCode { get; set; }
    public Guid? ExecutionStartedByAccountId { get; set; }
    public DateTimeOffset? ExecutionStartedAt { get; set; }
    public int Version { get; set; }
    public ICollection<ServiceOrderItem> Items { get; set; } = new List<ServiceOrderItem>();
    public ICollection<CSVC.Core.RepairRequests.RepairRequestAttempt> RepairRequestAttempts { get; set; } = [];
    public ICollection<ExportSlip> ExportSlips { get; set; } = new List<ExportSlip>();
}

public sealed class ServiceOrderItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ServiceOrderId { get; set; }
    public int ItemNo { get; set; }
    public Guid DeviceId { get; set; }
    public ExecutionMethod ExecutionMethod { get; set; }
    public ServiceItemStatus? ExecutionStatus { get; set; }
    public string? WorkDescription { get; set; }
    public string? ResultDescription { get; set; }
    public Guid? ResultRecordedByAccountId { get; set; }
    public DateTimeOffset? ResultRecordedAt { get; set; }
    public Guid? ResultRequestId { get; set; }
    public string? Notes { get; set; }
    public required string DeviceCodeSnapshot { get; set; }
    public required string DeviceNameSnapshot { get; set; }
    public string? SerialSnapshot { get; set; }
    public int Version { get; set; }
    public Guid? MaintenancePeriodId { get; set; }
    public DeviceMaintenancePeriod? MaintenancePeriod { get; set; }
    public DateOnly? PerformedOn { get; set; }
    public Guid? DamageSessionId { get; set; }
    public CSVC.Core.DamageReports.DeviceDamageSession? DamageSession { get; set; }
    public RepairItemDetail? RepairDetail { get; set; }
}

public sealed class RepairItemDetail
{
    public Guid ServiceOrderItemId { get; set; }
    // Optional report linkage; database validates the report device and Repair subtype.
    public Guid? DamageReportId { get; set; }
    public CSVC.Core.DamageReports.DamageReport? DamageReport { get; set; }
}

public sealed class ExportSlip
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ServiceOrderId { get; set; }
    public int SequenceNo { get; set; }
    public required string DisplayCode { get; set; }
    public ServiceWorkflowStatus Status { get; set; }
    // Nullable only for historical exports created before supplier selection was introduced.
    public Guid? FacilityId { get; set; }
    public Supplier? Facility { get; set; }
    public required string FacilityNameSnapshot { get; set; }
    public string? FacilityAddressSnapshot { get; set; }
    public string? FacilityContactSnapshot { get; set; }
    public DateTimeOffset? PlannedExportAt { get; set; }
    public string? Notes { get; set; }
    public Guid CreatedByAccountId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid CreateRequestId { get; set; }
    public required string CreateRequestHash { get; set; }
    public Guid? ApprovedByAccountId { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public Guid? ApprovalRequestId { get; set; }
    public Guid? LastEditedByAccountId { get; set; }
    public DateTimeOffset? LastEditedAt { get; set; }
    public Guid? EditRequestId { get; set; }
    public Guid? CanceledByAccountId { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public Guid? CancelRequestId { get; set; }
    public string? CancelReason { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int Version { get; set; }
    public ICollection<ExportSlipItem> Items { get; set; } = new List<ExportSlipItem>();
}

public sealed class ExportSlipItem
{
    public ExportReturnSlipItem? ReturnItem { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ExportSlipId { get; set; }
    public Guid ServiceOrderItemId { get; set; }
    public required string DeviceCodeSnapshot { get; set; }
    public required string DeviceNameSnapshot { get; set; }
    public string? SerialSnapshot { get; set; }
    public ExportResult? Result { get; set; }
    public Guid? ResultRecordedByAccountId { get; set; }
    public DateTimeOffset? ResultRecordedAt { get; set; }
    public Guid? ResultRequestId { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientContact { get; set; }
    public string? FailureReason { get; set; }
    public string? EvidenceRef { get; set; }
    public int Version { get; set; } = 1;
}

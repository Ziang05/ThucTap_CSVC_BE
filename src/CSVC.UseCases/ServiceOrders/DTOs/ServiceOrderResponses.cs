using CSVC.Core.ServiceOrders;

namespace CSVC.UseCases.ServiceOrders.DTOs;

public sealed record ServiceOrderDto(string DisplayCode, ServiceOrderType OrderType, ServiceWorkflowStatus Status,
    string CreatedByAccountCode, DateTimeOffset CreatedAt, string? ApprovedByAccountCode, DateTimeOffset? ApprovedAt,
    string? CanceledByAccountCode, DateTimeOffset? CanceledAt, string? CancelReason, DateTimeOffset? CompletedAt,
    string? Notes, int Version, int ItemCount, IReadOnlyList<ServiceOrderItemDto> Items, IReadOnlyList<ExportSlipDto> ExportSlips)
{
    public string? SpecializedHandlingReason { get; init; }
    public string? SourceRequestCode { get; init; }
    public string? ExecutionStartedByAccountCode { get; init; }
    public DateTimeOffset? ExecutionStartedAt { get; init; }
    public bool CanExecute { get; init; }
    public bool IsTaskRepair { get; init; }
    public bool CanEditDraft { get; init; }
}

public sealed record ServiceOrderItemDto(int ItemNo, string DeviceCode, string DeviceName, string? Serial,
    ExecutionMethod ExecutionMethod, ServiceItemStatus? ExecutionStatus, string? WorkDescription,
    string? ResultDescription, string? ResultRecordedByAccountCode, DateTimeOffset? ResultRecordedAt, string? Notes, int Version)
{
    public bool? CanExecute { get; init; }
    public bool? HeldByAnotherOrder { get; init; }
    public string? DamageReportCode { get; init; }
    public Guid? DamageSessionId { get; init; }
    public Guid? MaintenancePeriodId { get; init; }
    public DateOnly? MaintenanceDueOn { get; init; }
    public DateOnly? PerformedOn { get; init; }
}

public sealed record ExportSlipDto(string DisplayCode, string ServiceOrderCode, ServiceOrderType OrderType,
    int SequenceNo, ServiceWorkflowStatus Status, string FacilityName, string? FacilityAddress, string? FacilityContact,
    DateTimeOffset? PlannedExportAt, string? Notes, string CreatedByAccountCode, DateTimeOffset CreatedAt,
    string? ApprovedByAccountCode, DateTimeOffset? ApprovedAt,
    string? LastEditedByAccountCode, DateTimeOffset? LastEditedAt,
    string? CanceledByAccountCode, DateTimeOffset? CanceledAt, string? CancelReason,
    DateTimeOffset? CompletedAt, int Version, IReadOnlyList<ExportSlipItemDto> Items)
{
    public string? FacilityCode { get; init; }
    public bool? CanManageAssignedItems { get; init; }
}

public sealed record ExportSlipItemDto(int ItemNo, string DeviceCode, string DeviceName, string? Serial,
    ExportResult? Result, string? ResultRecordedByAccountCode, DateTimeOffset? ResultRecordedAt,
    string? RecipientName, string? RecipientContact, string? FailureReason, string? EvidenceRef, int Version,
    bool Returned)
{
    public bool? CanExecute { get; init; }
    public string? ReturnSlipCode { get; init; }
    public string? ReceivedByAccountCode { get; init; }
    public DateTimeOffset? ReceivedAt { get; init; }
    public CSVC.Core.Devices.DeviceCondition? ConditionAtReturn { get; init; }
    public string? ReturnNote { get; init; }
    public ExportGuardState? GuardState { get; init; }
}

public sealed record ExportReturnDto(string DisplayCode, string ExportSlipCode, int SequenceNo, string Status,
    string FacilityName, string HandoverPersonName, string? HandoverPersonContact,
    string ReceivedByAccountCode, DateTimeOffset ReceivedAt, string CreatedByAccountCode, DateTimeOffset CreatedAt,
    string? Notes, int Version, IReadOnlyList<ExportReturnItemDto> Items);
public sealed record ExportReturnItemDto(int ItemNo, string DeviceCode, string DeviceName, string? Serial,
    CSVC.Core.Devices.DeviceCondition ConditionAtReturn, string? ReturnNote);

public sealed record ServiceHistoryDto(string ActionCode, string Outcome, DateTimeOffset OccurredAt,
    string? ActorAccountCode, int? ItemNo, string? RelatedExportSlipCode, string? ReasonCode, string? BeforeData, string? AfterData);

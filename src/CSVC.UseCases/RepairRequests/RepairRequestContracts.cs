using System.ComponentModel.DataAnnotations;
using CSVC.Core.ServiceOrders;

namespace CSVC.UseCases.RepairRequests;

public sealed record NewRepairRequest(Guid RequestId,
    [Required, StringLength(200)] string Title,
    [Required, MinLength(1), MaxLength(50)] IReadOnlyList<NewRepairLine> Lines);

public sealed record NewRepairLine(
    [Required, StringLength(32)] string DeviceCode,
    [Required, StringLength(1000)] string Description);

public sealed record AssignRepairRequest(int Version,
    [Required, MinLength(1), MaxLength(50)] IReadOnlyList<Guid> LineIds,
    [Required, StringLength(32)] string AssigneeCode);

public sealed record StartRepairAttempt(Guid RequestId,
    [EnumDataType(typeof(ExecutionMethod))] ExecutionMethod Method);

public sealed record CloseRepairRequest(int Version,
    [Required, MaxLength(50)] IReadOnlyList<Guid> StopLineIds,
    [StringLength(1000)] string? Reason);

public sealed record RepairRequestSummary(string Code, string Title, string DepartmentCode, DateTimeOffset CreatedAt, bool Closed);

public sealed record RepairRequestDetail(string Code, string Title, string DepartmentCode,
    DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt, string? CloseReason, int Version,
    bool CanManage, bool CanClose, IReadOnlyList<RepairLineDetail> Lines);

public sealed record RepairLineDetail(Guid Id, string DeviceCode, string DeviceName, string Description,
    bool Stopped, bool HasResult, bool CanAssign, string? AssignmentBlock, RepairTaskDetail? Task,
    IReadOnlyList<RepairAttemptDetail> Attempts);

public sealed record RepairTaskDetail(Guid Id, string AssigneeCode, string AssigneeName,
    DateTimeOffset AssignedAt, bool SessionClosed, bool CanStart);

public sealed record RepairAttemptDetail(string Code, ExecutionMethod Method, ServiceWorkflowStatus Status,
    ServiceItemStatus? Result, string? Description, IReadOnlyList<RepairShipmentDetail> Shipments);

public sealed record RepairShipmentDetail(string ExportCode, ExportResult? Result, string? ReturnCode);

public sealed record RepairOption(string Code, string Name);

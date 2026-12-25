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
    [StringLength(32)] string? AssigneeCode = null,
    [MinLength(1), MaxLength(50)] IReadOnlyList<string>? AssigneeCodes = null);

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
    DateTimeOffset AssignedAt, bool SessionClosed, bool CanStart)
{
    public IReadOnlyList<RepairOption> Assignees { get; init; } = [];
    public RepairTaskCreationBlock? CreationBlock { get; init; }
}

public sealed record RepairAttemptDetail(string Code, ExecutionMethod Method, ServiceWorkflowStatus Status,
    ServiceItemStatus? Result, string? Description, IReadOnlyList<RepairShipmentDetail> Shipments);

public sealed record RepairShipmentDetail(string ExportCode, ExportResult? Result, string? ReturnCode)
{
    public ServiceWorkflowStatus Status { get; init; }
}

public sealed record RepairOption(string Code, string Name);

public enum RepairTaskStatus { Assigned, InProgress, AwaitingReturn, Completed, Failed, NotExecuted, Stopped, Unassigned, Draft, PendingApproval }

public enum RepairTaskCreationBlock
{
    RequestClosed, Stopped, Completed, AwaitingReturn, OrderInProgress, PendingApproval, DraftExists,
    NoPermission, AssigneeRequired, DeviceNotReceived, DeviceMissing, DeviceLocked, DeviceNotDamaged,
    DeviceInReceipt, DeviceInLoan, DeviceInTransfer, DeviceInService, DeviceInExport
}

public enum RepairTaskSort { Date, Device, Department, Status }

public sealed class RepairTaskQuery
{
    [StringLength(200)] public string? Search { get; init; }
    [EnumDataType(typeof(RepairTaskStatus))] public RepairTaskStatus? Status { get; init; }
    [StringLength(32)] public string? DepartmentCode { get; init; }
    [StringLength(200)] public string? Assignee { get; init; }
    [StringLength(64)] public string? OrderCode { get; init; }
    [EnumDataType(typeof(ExecutionMethod))] public ExecutionMethod? Method { get; init; }
    [EnumDataType(typeof(ServiceItemStatus))] public ServiceItemStatus? Result { get; init; }
    public bool? Assigned { get; init; }
    public bool? HasOrder { get; init; }
    public DateTimeOffset? TaskFrom { get; init; }
    public DateTimeOffset? TaskTo { get; init; }
    [EnumDataType(typeof(RepairTaskSort))] public RepairTaskSort SortBy { get; init; }
    public bool OpenOnly { get; init; }
    public bool Descending { get; init; } = true;
    [Range(1, 1000000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

public sealed record RepairTaskRow(Guid Id, Guid? LineId, string? RequestCode, string? RequestTitle,
    string DeviceCode, string DeviceName, string DepartmentCode, string? AssigneeCode, string? AssigneeName,
    DateTimeOffset OpenedAt, DateTimeOffset? AssignedAt, RepairTaskStatus Status, bool CanCreateRepair,
    IReadOnlyList<RepairTaskOrderRow> Orders)
{
    public IReadOnlyList<RepairOption> Assignees { get; init; } = [];
    public string? WorkDescription { get; init; }
    public RepairTaskCreationBlock? CreationBlock { get; init; }
}

public sealed record RepairTaskOrderRow(string Code, int ItemNo, ServiceWorkflowStatus Status,
    ServiceItemStatus? Result, ExecutionMethod Method);

public enum RepairRequestListStatus { AwaitingAssignment, Assigned, InProgress, ReadyToClose, Closed, ClosedEarly }
public enum RepairRequestAssignmentFilter { Unassigned, Partial, FullyAssigned, NeedsAssignment }
public enum RepairRequestSort { CreatedAt, Title, Code, Department, Status, Results }

public sealed class RepairRequestSearchQuery
{
    [StringLength(200)] public string? Search { get; init; }
    [StringLength(32)] public string? DepartmentCode { get; init; }
    [StringLength(200)] public string? Assignee { get; init; }
    [EnumDataType(typeof(RepairRequestListStatus))] public RepairRequestListStatus? Status { get; init; }
    [EnumDataType(typeof(RepairRequestAssignmentFilter))] public RepairRequestAssignmentFilter? Assignment { get; init; }
    public DateTimeOffset? CreatedFrom { get; init; }
    public DateTimeOffset? CreatedTo { get; init; }
    [EnumDataType(typeof(RepairRequestSort))] public RepairRequestSort SortBy { get; init; }
    public bool Descending { get; init; } = true;
    [Range(1, 1000000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

public sealed record RepairRequestListRow(string Code, string Title, string DepartmentCode, string DepartmentName,
    DateTimeOffset CreatedAt, RepairRequestListStatus Status, int DeviceCount, int AssignedCount, int ResultCount, int UnassignedCount);

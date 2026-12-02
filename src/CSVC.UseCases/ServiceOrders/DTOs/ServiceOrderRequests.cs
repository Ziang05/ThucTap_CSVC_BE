using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using CSVC.Core.ServiceOrders;
using CSVC.Core.Devices;

namespace CSVC.UseCases.ServiceOrders.DTOs;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CreateServiceOrderRequest
{
    [StringLength(32)] public string? SourceRequestCode { get; init; }
    [StringLength(1000)] public string? SpecializedHandlingReason { get; init; }
    public Guid RequestId { get; init; }
    [EnumDataType(typeof(ServiceOrderType))] public ServiceOrderType OrderType { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<ServiceItemRequest> Items { get; init; } = [];
    [StringLength(4000)] public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class EditServiceOrderDraftRequest
{
    public Guid RequestId { get; init; }
    [Required, Range(0, int.MaxValue)] public int? Version { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<ServiceItemRequest> Items { get; init; } = [];
    [StringLength(4000)] public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ServiceItemRequest
{
    public Guid? MaintenancePeriodId { get; init; }
    public Guid? DamageSessionId { get; init; }
    public bool OutsideDamageSession { get; init; }
    [StringLength(64)] public string? SourceLineCode { get; init; }
    [Required, StringLength(32)] public string DeviceCode { get; init; } = "";
    [EnumDataType(typeof(ExecutionMethod))] public ExecutionMethod ExecutionMethod { get; init; }
    [StringLength(64)] public string? DamageReportCode { get; init; }
    [StringLength(4000)] public string? WorkDescription { get; init; }
    [StringLength(4000)] public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CreateExportSlipRequest
{
    public Guid RequestId { get; init; }
    [Required, StringLength(64)] public string ServiceOrderCode { get; init; } = "";
    [Required, StringLength(64)] public string FacilityCode { get; init; } = "";
    public DateTimeOffset? PlannedExportAt { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<int> ItemNos { get; init; } = [];
    [StringLength(4000)] public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ServiceTransitionRequest
{
    public Guid RequestId { get; init; }
    [Range(0, int.MaxValue)] public int? Version { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ReturnServiceOrderRequest
{
    public Guid RequestId { get; init; }
    [Required, Range(0, int.MaxValue)] public int? Version { get; init; }
    [Required, StringLength(1000)] public string Reason { get; init; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CancelServiceOrderRequest
{
    public Guid RequestId { get; init; }
    [Range(0, int.MaxValue)] public int? Version { get; init; }
    [Required, StringLength(1000)] public string Reason { get; init; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RecordServiceResultsRequest
{
    public Guid RequestId { get; init; }
    [Range(0, int.MaxValue)] public int? Version { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<ServiceItemResultRequest> Items { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ServiceItemResultRequest
{
    [Range(0, int.MaxValue)] public int? Version { get; init; }
    public DateOnly? PerformedOn { get; init; }
    [Range(1, 100)] public int ItemNo { get; init; }
    [EnumDataType(typeof(ServiceItemStatus))] public ServiceItemStatus Result { get; init; }
    [Required, StringLength(4000)] public string Description { get; init; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RecordExportResultRequest
{
    public Guid RequestId { get; init; }
    [Range(0, int.MaxValue)] public int? Version { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<ExportItemResultRequest> Items { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ExportItemResultRequest
{
    [Range(1, 100)] public int ItemNo { get; init; }
    [EnumDataType(typeof(ExportResult))] public ExportResult Result { get; init; }
    [StringLength(255)] public string? RecipientName { get; init; }
    [StringLength(255)] public string? RecipientContact { get; init; }
    [StringLength(4000)] public string? FailureReason { get; init; }
    [StringLength(4000)] public string? EvidenceRef { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class EditExportSlipRequest
{
    public Guid RequestId { get; init; }
    [Required, Range(0, int.MaxValue)] public int? Version { get; init; }
    [Required, StringLength(64)] public string FacilityCode { get; init; } = "";
    public DateTimeOffset? PlannedExportAt { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<int> ItemNos { get; init; } = [];
    [StringLength(4000)] public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CreateExportReturnRequest
{
    public Guid RequestId { get; init; }
    [Required, StringLength(64)] public string ExportSlipCode { get; init; } = "";
    [Required, StringLength(255)] public string HandoverPersonName { get; init; } = "";
    [StringLength(255)] public string? HandoverPersonContact { get; init; }
    [Required, StringLength(32)] public string ReceivedByAccountCode { get; init; } = "";
    public DateTimeOffset ReceivedAt { get; init; }
    [StringLength(4000)] public string? Notes { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<ReturnItemRequest> Items { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ReturnItemRequest
{
    [Range(1,100)] public int ItemNo { get; init; }
    [EnumDataType(typeof(DeviceCondition))] public DeviceCondition ConditionAtReturn { get; init; }
    [StringLength(4000)] public string? ReturnNote { get; init; }
    public ExternalServiceResultRequest? ServiceResult { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ExternalServiceResultRequest
{
    [Required, EnumDataType(typeof(ServiceItemStatus))] public ServiceItemStatus? Result { get; init; }
    [Required, StringLength(4000)] public string Description { get; init; } = "";
    [Range(0, int.MaxValue)] public int? Version { get; init; }
}

public sealed class ExportReturnListQuery
{
    [StringLength(64)] public string? ExportSlipCode { get; init; }
    [Range(1, 1_000_000)] public int Page { get; init; } = 1;
    [Range(1,100)] public int PageSize { get; init; } = 20;
}

public sealed class ServiceOrderListQuery
{
    [StringLength(64)] public string? Search { get; init; }
    [EnumDataType(typeof(ServiceOrderType))] public ServiceOrderType? OrderType { get; init; }
    [EnumDataType(typeof(ServiceWorkflowStatus))] public ServiceWorkflowStatus? Status { get; init; }
    [StringLength(32)] public string? DeviceCode { get; init; }
    [StringLength(32)] public string? CreatedByAccountCode { get; init; }
    [StringLength(64)] public string? DamageReportCode { get; init; }
    [EnumDataType(typeof(ExecutionMethod))] public ExecutionMethod? ExecutionMethod { get; init; }
    [EnumDataType(typeof(ServiceItemStatus))] public ServiceItemStatus? ItemStatus { get; init; }
    public DateTimeOffset? CreatedFrom { get; init; }
    public DateTimeOffset? CreatedTo { get; init; }
    [Range(1, 1_000_000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

public sealed class ExportSlipListQuery
{
    [StringLength(64)] public string? ServiceOrderCode { get; init; }
    [StringLength(64)] public string? Search { get; init; }
    [StringLength(255)] public string? Facility { get; init; }
    [StringLength(32)] public string? DeviceCode { get; init; }
    [EnumDataType(typeof(ServiceOrderType))] public ServiceOrderType? OrderType { get; init; }
    [EnumDataType(typeof(ExportResult))] public ExportResult? ItemResult { get; init; }
    public DateTimeOffset? PlannedFrom { get; init; }
    public DateTimeOffset? PlannedTo { get; init; }
    public DateTimeOffset? CreatedFrom { get; init; }
    public DateTimeOffset? CreatedTo { get; init; }
    [EnumDataType(typeof(ServiceWorkflowStatus))] public ServiceWorkflowStatus? Status { get; init; }
    [Range(1, 1_000_000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

public sealed class ServiceHistoryQuery
{
    [Range(1, 1_000_000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

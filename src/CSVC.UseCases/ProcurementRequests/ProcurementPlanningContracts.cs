using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using CSVC.Core.ProcurementRequests;

namespace CSVC.UseCases.ProcurementRequests;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SaveStockFulfillment
{
    public Guid RequestId { get; init; }
    [Range(1, int.MaxValue)] public int Version { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<StockFulfillmentPlan> Lines { get; init; } = [];
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class StockFulfillmentPlan
{
    [Required, StringLength(64)] public string SourceLineCode { get; init; } = "";
    [Range(typeof(decimal), "0", "1000000")] public decimal Quantity { get; init; }
    [Required, MaxLength(200)] public List<string> DeviceCodes { get; init; } = [];
}
public sealed class ProcurementDeviceQuery
{
    [StringLength(200)] public string? Search { get; init; }
    [Range(1, 1000000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}
public sealed class ProcurementTaskLineQuery : ProcurementQuery
{
    [EnumDataType(typeof(ProcurementLineKind))] public ProcurementLineKind? LineKind { get; init; }
    [StringLength(200)] public string? ItemSearch { get; init; }
    [StringLength(200)] public string? TaskSearch { get; init; }
    [StringLength(200)] public string? RequestSearch { get; init; }
}
public sealed record ProcurementTaskLineKey(string TaskCode, string SourceLineCode);
public sealed record ProcurementTaskLineDto(ProcurementSummary Task, string? ParentRequestTitle, string RequestingDepartmentName,
    ProcurementLineDto Line, ProcurementStockLine Stock);
public sealed record ProcurementDeviceOption(string DeviceCode, string Name, string? SerialNumber, string CategoryCode, bool Selected);
public sealed record ProcurementReceivedDevice(string SourceLineCode, string DeviceCode, string Name, string? SerialNumber,
    string ReceiptCode, string ReceiptPath, DateTimeOffset? ReceivedAt, string AllocationStatus);

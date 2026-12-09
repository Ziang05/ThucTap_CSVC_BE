using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace CSVC.UseCases.ProcurementRequests;

public enum ProcurementDocumentKind { EquipmentReceipt, MaterialReceipt, EquipmentAllocation, MaterialIssue }

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class ProcurementDocumentSelection
{
    [EnumDataType(typeof(ProcurementDocumentKind))] public ProcurementDocumentKind Kind { get; init; }
    [Required, MinLength(1), MaxLength(100)] public List<ProcurementDocumentLine> Lines { get; init; } = [];
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CreateProcurementDocument : ProcurementDocumentSelection
{
    public Guid RequestId { get; init; }
    [Required, StringLength(1000)] public string Reason { get; init; } = "";
    [StringLength(64)] public string? SupplierCode { get; init; }
    public DateOnly? DeliveryDate { get; init; }
    [StringLength(100)] public string? DeliveryBatch { get; init; }
    [StringLength(64)] public string? Reference { get; init; }
    [StringLength(32)] public string? ResponsibleAccountCode { get; init; }
    [StringLength(4000)] public string? Notes { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProcurementDocumentLine
{
    [Required, StringLength(32)] public string TaskCode { get; init; } = "";
    [Required, StringLength(64)] public string SourceLineCode { get; init; } = "";
    [Range(1, int.MaxValue)] public int Version { get; init; }
    [Range(typeof(decimal), "0", "1000000")] public decimal Quantity { get; init; }
    [StringLength(32)] public string? LocationCode { get; init; }
    [Required, MaxLength(200)] public List<ProcurementIncomingDevice> Devices { get; init; } = [];
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProcurementIncomingDevice
{
    [Required, StringLength(200)] public string Name { get; init; } = "";
    [StringLength(32)] public string? DeviceCode { get; init; }
    [StringLength(100)] public string? SerialNumber { get; init; }
}
public sealed record ProcurementDocumentPreview(string DepartmentCode, string DepartmentName, bool InternalUse,
    IReadOnlyList<ProcurementDocumentPreviewLine> Lines);
public sealed record ProcurementDocumentPreviewLine(string TaskCode, string SourceLineCode, int Version, string Description,
    string Unit, decimal QuantityLimit, string? CategoryCode, string? MaterialCode, int DecimalPlaces,
    IReadOnlyList<ProcurementDeviceOption> Devices, IReadOnlyList<ProcurementStockPosition> Positions);
public sealed record ProcurementCreatedDocument(string Kind, string DocumentCode, string Path);

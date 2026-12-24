using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using CSVC.Core.Devices;

namespace CSVC.UseCases.Devices.DTOs;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CreateDeviceRequest
{
    [StringLength(32)] public string? DeviceCode { get; init; }
    [Required, StringLength(200)] public string Name { get; init; } = "";
    [Required, StringLength(64)] public string CategoryCode { get; init; } = "";
    [Required, StringLength(32)] public string DepartmentCode { get; init; } = "";
    [StringLength(32)] public string? ResponsibleAccountCode { get; init; }
    [EnumDataType(typeof(DeviceCondition))] public DeviceCondition Condition { get; init; } = DeviceCondition.Good;
    [StringLength(100)] public string? SerialNumber { get; init; }
    [StringLength(64)] public string? ManufacturerCode { get; init; }
    [StringLength(120)] public string? Model { get; init; }
    public DateOnly? PurchaseDate { get; init; }
    [StringLength(64)] public string? PaidInvoiceCode { get; init; }
    [Range(typeof(decimal), "0", "9999999999999999.99")] public decimal? PurchasePrice { get; init; }
    public DateOnly? WarrantyExpiryDate { get; init; }
    [StringLength(32)] public string? AreaCode { get; init; }
    [StringLength(4000)] public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UpdateDeviceRequest
{
    private string? areaCode;
    private string? categoryCode;

    [Required, StringLength(200)] public string Name { get; init; } = "";
    [StringLength(100)] public string? SerialNumber { get; init; }
    [StringLength(64)] public string? ManufacturerCode { get; init; }
    [StringLength(120)] public string? Model { get; init; }
    public DateOnly? PurchaseDate { get; init; }
    [StringLength(64)] public string? PaidInvoiceCode { get; init; }
    [Range(typeof(decimal), "0", "9999999999999999.99")] public decimal? PurchasePrice { get; init; }
    public DateOnly? WarrantyExpiryDate { get; init; }
    [StringLength(32)]
    public string? AreaCode
    {
        get => areaCode;
        init
        {
            areaCode = value;
            HasAreaCode = true;
        }
    }
    internal bool HasAreaCode { get; private set; }
    [StringLength(64)]
    public string? CategoryCode
    {
        get => categoryCode;
        init
        {
            categoryCode = value;
            HasCategoryCode = true;
        }
    }
    internal bool HasCategoryCode { get; private set; }
    [StringLength(4000)] public string? Notes { get; init; }
    [RegularExpression("^[A-Fa-f0-9]{64}$")] public string? Version { get; init; }
}

public enum DeviceAvailability { Available, Reserved, OnLoan, TransferPending, NotReceived, Disposed }
public enum DeviceSortBy { DeviceCode, Name, Category, Department }
public enum DeviceSortDirection { Asc, Desc }
public enum DeviceWorkflowEligibility { Loan, Transfer, Recovery }

public enum DeviceCategoryScope { Exact, Subtree }

public sealed class DeviceListQuery
{
    public bool IncludeDisposed { get; init; }
    public bool IncludeMaintenanceDue { get; init; }
    [EnumDataType(typeof(DeviceUseState))] public DeviceUseState? UseState { get; init; }
    [EnumDataType(typeof(DeviceWorkflowEligibility))] public DeviceWorkflowEligibility? EligibleFor { get; init; }
    [StringLength(32)] public string? ParentDeviceCode { get; set; }
    [StringLength(200)] public string? Search { get; init; }
    [StringLength(64)] public string? CategoryCode { get; init; }
    [EnumDataType(typeof(DeviceCategoryScope))] public DeviceCategoryScope CategoryScope { get; init; }
    [EnumDataType(typeof(DeviceCondition))] public DeviceCondition? Condition { get; init; }
    [StringLength(32)] public string? DepartmentCode { get; init; }
    [StringLength(32)] public string? AreaCode { get; init; }
    [EnumDataType(typeof(DeviceAvailability))] public DeviceAvailability? Availability { get; init; }
    [EnumDataType(typeof(DeviceSortBy))]
    public DeviceSortBy SortBy { get; init; } = DeviceSortBy.DeviceCode;
    [EnumDataType(typeof(DeviceSortDirection))]
    public DeviceSortDirection SortDirection { get; init; } = DeviceSortDirection.Asc;
    [Range(1, 1_000_000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

public sealed class DeviceHistoryQuery
{
    [StringLength(64)] public string? ActionCode { get; init; }
    [RegularExpression("(?i)^(DEVICE|RECEIPT|LOAN|TRANSFER|DISPOSAL)$")] public string? EventType { get; init; }
    [StringLength(32)] public string? DeviceCode { get; init; }
    [StringLength(32)] public string? DepartmentCode { get; init; }
    [StringLength(32)] public string? ActorAccountCode { get; init; }
    public DateTimeOffset? FromDate { get; init; }
    public DateTimeOffset? ToDate { get; init; }
    [Range(1, 1_000_000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class PutDeviceIntoUseRequest
{
    [Required, StringLength(32)] public string ResponsibleAccountCode { get; init; } = "";
    [StringLength(32)] public string? AreaCode { get; init; }
    [StringLength(1000)] public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PutDeviceIntoUseBatchRequest
{
    [Required, StringLength(32)] public string SourceRequestCode { get; init; } = "";
    [Required, MinLength(1), MaxLength(200)] public List<PutDeviceIntoUseItem> Items { get; init; } = [];
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PutDeviceIntoUseItem : PutDeviceIntoUseRequest
{
    [Required, StringLength(32)] public string DeviceCode { get; init; } = "";
    [Required, StringLength(64)] public string SourceLineCode { get; init; } = "";
}

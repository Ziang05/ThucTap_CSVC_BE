using CSVC.Core.Common;
using CSVC.Core.Devices;
using CSVC.UseCases.Common;

namespace CSVC.UseCases.Devices.DTOs;

public sealed record DeviceDto(
    string DeviceCode, string? Barcode, string Name, string CategoryCode, string CategoryName,
    string DepartmentCode, string DepartmentName, string? AreaCode,
    DeviceCondition Condition, DeviceAvailability Availability, string? ResponsibleAccountCode,
    string? ResponsibleFullName, string? ManufacturerCode, string? ManufacturerName,
    string? Model, string? SerialNumber, DateOnly? PurchaseDate, string? PaidInvoiceCode,
    decimal? PurchasePrice, DateOnly? WarrantyExpiryDate, string? Notes, string Version,
    string? ParentDeviceCode = null, string? ParentDeviceName = null, bool IsComponent = false, int Quantity = 0)
{
    public DeviceUseState UseState { get; init; }
    public DateOnly? MaintenanceDueOn { get; init; }
    public string? ActiveLoanCode { get; init; }
    public string? BorrowerDepartmentCode { get; init; }
    public string? BorrowerDepartmentName { get; init; }
    public DateTimeOffset? LoanDueAt { get; init; }
    public DateTimeOffset? DisposedAt { get; init; }
    public string? DisposalCode { get; init; }
    public IReadOnlyList<DeviceReservationDto> Reservations { get; init; } = [];
}

public enum DeviceReservationType { Receipt, Loan, Transfer, Recovery, Allocation, Maintenance, Repair, Export, Disposal }

public sealed record DeviceReservationDto(DeviceReservationType? DocumentType, string? DocumentCode,
    string? DocumentPath, DateTimeOffset? HeldAt, string? State)
{
    public static DeviceReservationDto ForDocument(DeviceReservationType type, string code, DateTimeOffset heldAt,
        string? state, bool sourceInitiatedRecovery)
        => new(type, code, $"{PagePath(type, sourceInitiatedRecovery)}?code={Uri.EscapeDataString(code)}", heldAt, state);

    private static string PagePath(DeviceReservationType type, bool sourceInitiatedRecovery) => type switch
    {
        DeviceReservationType.Receipt => "/receipts",
        DeviceReservationType.Loan => "/loans",
        DeviceReservationType.Transfer or DeviceReservationType.Allocation => "/transfers",
        DeviceReservationType.Recovery => sourceInitiatedRecovery ? "/transfers" : "/recovery",
        DeviceReservationType.Maintenance => "/maintenance",
        DeviceReservationType.Repair => "/repairs",
        DeviceReservationType.Export => "/export-slips",
        DeviceReservationType.Disposal => "/device-disposals",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };
}

public sealed record DeviceParentUpdateRequest(string? ParentDeviceCode);

public sealed record DeviceHistoryDto(
    string ActionCode, string Outcome, DateTimeOffset OccurredAt, string? ActorAccountCode,
    string? ActorFullName, string? ReasonCode, string? ChangedFields, string? BeforeData, string? AfterData,
    string EventType = "DEVICE", string? BusinessCode = null, string? DeviceCode = null, string? DeviceName = null,
    string? DepartmentCode = null, string? DocumentPath = null);

public sealed record DeviceHistoryPage(PagedResult<DeviceHistoryDto> Result);

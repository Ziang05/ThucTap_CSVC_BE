using CSVC.Core.Devices;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Exceptions;

namespace CSVC.UseCases.Devices;

public interface IDeviceReservationPolicy
{
    void RequireAvailable(bool operationValid, bool serviceHeld);
    Task RequireAsync(Device device, bool allowServiceHold, DeviceOperationKind? ownerKind = null,
        Guid? ownerId = null, CancellationToken ct = default);
}

public sealed class DeviceReservationPolicy(IUnitOfWork uow, IRepository<ServiceOrderDeviceHold> serviceHolds)
    : IDeviceReservationPolicy
{
    public async Task RequireAsync(Device device, bool allowServiceHold, DeviceOperationKind? ownerKind = null,
        Guid? ownerId = null, CancellationToken ct = default)
    {
        var operationValid = ownerKind is { } kind && ownerId is { } id
            ? await uow.DeviceOperationHolds.IsOwnedByAsync(device.DeviceCode, kind, id, ct)
            : !await uow.DeviceOperationHolds.ExistsForDeviceAsync(device.Id, ct);
        var serviceHeld = operationValid && !allowServiceHold && await serviceHolds.ExistsAsync(h => h.DeviceId == device.Id, ct);
        RequireAvailable(operationValid, serviceHeld);
    }

    public void RequireAvailable(bool operationValid, bool serviceHeld)
    {
        if (!operationValid || serviceHeld)
            throw new UseCaseException(FailureKind.Conflict, "DEVICE_BUSY", "The device is reserved or its reservation no longer belongs to this document.");
    }
}

public static class DisposalHoldProtection
{
    public static async Task RequireUnheldForDisposalAsync(this IDeviceOperationHoldRepository holds,
        IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
    {
        if (deviceIds.Count > 0 && (await holds.FindDisposalHoldsAsync(deviceIds, ct)).Count > 0)
            throw new UseCaseException(FailureKind.Conflict, "DEVICE_BUSY", "A selected device is reserved for disposal.");
    }
}

using CSVC.Core.Common;
using CSVC.Core.Devices;
using CSVC.Core.Materials;
using CSVC.Core.ProcurementRequests;

namespace CSVC.UseCases.ProcurementRequests;

public sealed partial class ProcurementWorkflow
{
    public async Task PrepareStockAllocationAsync(string? sourceCode, string sourceLineCode, Device device, Guid targetDepartmentId, Guid actorId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceCode)) return;
        await assignment.RequireAsync(sourceCode, actorId, ct);
        var request = await requests.GetAsync(sourceCode, true, ct) ?? throw Invalid("Source task not found.");
        if (request.StockPlanConfirmedAt is null) return;
        var line = request.Lines.SingleOrDefault(l => l.SourceLineCode == BusinessCode.Normalize(sourceLineCode));
        if (line is null || !await uow.Departments.ExistsAsync(d => d.Id == targetDepartmentId && d.Code == request.RequestingDepartmentCode && d.Status == EntityStatus.Active, ct))
            throw Invalid("Reserved stock must be allocated to its source line and requesting department.");
        var reservation = await stockReservations.FirstOrDefaultAsync(r => r.RequestId == request.Id && r.RequestLineId == line.Id
            && r.DeviceId == device.Id && r.ConsumedQuantity == 0, ct);
        if (reservation is null) return; // New incoming equipment is validated through receipt bindings in AttachAsync.
        if (!await uow.DeviceOperationHolds.ReleaseAsync(device.DeviceCode, DeviceOperationKind.Procurement, request.Id, ct))
            throw Conflict("DEVICE_BUSY", "The task no longer owns the stock reservation.");
        // The caller acquires the transfer hold before the outer transaction commits.
    }

    public async Task ReleaseStockReservationsAsync(ProcurementRequest request, CancellationToken ct)
    {
        var reservations = await stockReservations.FindAsync(r => r.RequestId == request.Id, ct);
        foreach (var reservation in reservations.Where(r => r.DeviceId != null && r.ConsumedQuantity == 0))
        {
            var device = (await uow.Devices.GetByIdAsync(reservation.DeviceId!.Value, ct))!;
            if (!await uow.DeviceOperationHolds.ReleaseAsync(device.DeviceCode, DeviceOperationKind.Procurement, request.Id, ct))
                throw Conflict("SOURCE_FULFILLMENT_IN_USE", "A selected device is already controlled by another document.");
        }
        await stockReservations.DeleteRangeAsync(reservations, ct);
    }

    public async Task RequireMaterialReservationsAsync(MaterialDocument document, CancellationToken ct, Guid? replacingPlanForTask = null)
    {
        if (replacingPlanForTask is not null && replacingPlanForTask != document.ProcurementRequestId)
            throw Invalid("The replacement plan must belong to its source task.");
        if (document.Kind is not (MaterialDocumentKind.Issue or MaterialDocumentKind.Adjustment)) return;
        var warehouseIds = (await materialWarehouses.FindAsync(w => w.DepartmentId == document.DepartmentId && w.Status == EntityStatus.Active, ct)).Select(w => w.Id).ToArray();
        var locationIds = (await materialLocations.FindAsync(l => warehouseIds.Contains(l.WarehouseId) && l.Status == EntityStatus.Active, ct)).Select(l => l.Id).ToArray();
        foreach (var group in document.Lines.GroupBy(l => l.MaterialId))
        {
            var consumed = document.Kind == MaterialDocumentKind.Issue ? group.Sum(l => l.Quantity) : Math.Max(-group.Sum(l => l.Quantity), 0);
            if (consumed == 0) continue;
            var total = (await materialBalances.FindAsync(b => b.MaterialId == group.Key && locationIds.Contains(b.LocationId), ct)).Sum(b => b.Quantity);
            var sourceIds = group.Where(l => l.ProcurementRequestLineId != null).Select(l => l.ProcurementRequestLineId!.Value).ToArray();
            var reservations = await stockReservations.FindAsync(r => r.MaterialId == group.Key, ct);
            var owned = replacingPlanForTask is { } taskId
                ? reservations.Where(r => r.RequestId == taskId).Sum(r => r.Quantity - r.ConsumedQuantity)
                : reservations.Where(r => sourceIds.Contains(r.RequestLineId)).Sum(r => Math.Min(r.Quantity - r.ConsumedQuantity,
                    group.Where(l => l.ProcurementRequestLineId == r.RequestLineId).Sum(l => l.Quantity)));
            var reserved = reservations.Sum(r => r.Quantity - r.ConsumedQuantity) - owned;
            if (consumed > total - reserved)
                throw Conflict("MATERIAL_STOCK_RESERVED", "Some material stock is committed to other tasks; the available balance cannot cover this operation.");
        }
    }

    private async Task ReconcileStockReservationsAsync(ProcurementRequest request, IReadOnlyList<RequestDocumentDto> documents, CancellationToken ct)
    {
        foreach (var snapshot in await stockReservations.FindAsync(r => r.RequestId == request.Id, ct))
        {
            var reservation = (await stockReservations.GetByIdAsync(snapshot.Id, ct))!;
            var line = request.Lines.Single(l => l.Id == reservation.RequestLineId);
            if (reservation.DeviceId is { } deviceId)
            {
                var device = (await uow.Devices.GetByIdAsync(deviceId, ct))!;
                var allocation = documents.FirstOrDefault(d => d.Kind is RequestDocumentKind.Allocation or RequestDocumentKind.InternalUse
                    && (d.Open || d.Executed) && d.Bindings.Any(b => b.SourceLineCode == line.SourceLineCode && b.DeviceCode == device.DeviceCode));
                if (allocation?.Executed == true) reservation.ConsumedQuantity = reservation.Quantity;
                else if (allocation is null && reservation.ConsumedQuantity == 0
                    && !await uow.DeviceOperationHolds.IsOwnedByAsync(device.DeviceCode, DeviceOperationKind.Procurement, request.Id, ct))
                {
                    if (!await uow.DeviceOperationHolds.TryAcquireAsync(new DeviceOperationHold { DeviceCode = device.DeviceCode, DeviceId = device.Id,
                        OperationKind = DeviceOperationKind.Procurement, OperationId = request.Id, HeldAt = clock.GetUtcNow() }, ct))
                        throw Conflict("DEVICE_BUSY", "The cancelled allocation's stock could not be restored to the task.");
                }
            }
            else
            {
                var issued = documents.Where(d => d.Kind == RequestDocumentKind.MaterialIssue && d.Executed)
                    .SelectMany(d => d.MaterialBindings ?? []).Where(b => b.SourceLineCode == line.SourceLineCode).Sum(b => b.Quantity);
                reservation.ConsumedQuantity = Math.Min(reservation.Quantity, issued);
            }
        }
    }
}

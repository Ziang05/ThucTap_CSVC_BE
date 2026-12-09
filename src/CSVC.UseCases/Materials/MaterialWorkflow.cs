using CSVC.Core.Materials;
using CSVC.Core.Common;
using CSVC.Core.ProcurementRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.ProcurementRequests;
using CSVC.UseCases.Abstractions.Persistence;

namespace CSVC.UseCases.Materials;

public sealed class MaterialWorkflow(IMaterialStore store, IRepository<MaterialItem> materials, IRepository<MaterialUnit> units,
    IRepository<MaterialLocation> locations, IRepository<MaterialWarehouse> warehouses, IRepository<MaterialBalance> balances,
    IRepository<ProcurementRequestEvent> requestEvents, IRepository<ProcurementStockReservation> stockReservations) : IMaterialWorkflow
{
    public async Task<IReadOnlyList<ProcurementStockLine>> RequestStockAsync(ProcurementRequest request, Guid departmentId, CancellationToken ct)
    {
        var warehouseIds = (await warehouses.FindAsync(w => w.DepartmentId == departmentId && w.Status == EntityStatus.Active, ct)).Select(w => w.Id).ToArray();
        var activeLocations = await locations.FindAsync(l => warehouseIds.Contains(l.WarehouseId) && l.Status == EntityStatus.Active, ct);
        var locationCodes = activeLocations.ToDictionary(l => l.Id, l => l.Code);
        var locationIds = locationCodes.Keys.ToArray();
        var resolved = await ResolveMaterialsAsync(request, ct);
        var inventory = await balances.FindAsync(b => locationIds.Contains(b.LocationId) && b.Quantity > 0, ct);
        var remaining = inventory.ToDictionary(b => (b.MaterialId, b.LocationId), b => b.Quantity);
        // Material commitments are reserved by catalog across active QTTB locations.
        // The owner can consume its commitment; other tasks and ordinary issues cannot.
        foreach (var group in (await stockReservations.FindAsync(r => r.MaterialId != null && r.RequestId != request.Id, ct)).GroupBy(r => r.MaterialId!.Value))
        {
            var reserved = group.Sum(r => r.Quantity - r.ConsumedQuantity);
            foreach (var balance in inventory.Where(b => b.MaterialId == group.Key).OrderByDescending(b => b.Quantity).ThenBy(b => locationCodes[b.LocationId], StringComparer.Ordinal))
            {
                var key = (balance.MaterialId, balance.LocationId);
                var take = Math.Min(reserved, remaining[key]); remaining[key] -= take; reserved -= take;
                if (reserved == 0) break;
            }
        }
        // Allocate the owner's confirmed quantities to their lines first. An earlier
        // unfulfilled line of the same catalog must not consume a later line's commitment.
        var ownedPositions = new Dictionary<Guid, List<ProcurementStockPosition>>();
        foreach (var reservation in await stockReservations.FindAsync(r => r.RequestId == request.Id && r.MaterialId != null && r.Quantity > r.ConsumedQuantity, ct))
        {
            var needed = reservation.Quantity - reservation.ConsumedQuantity;
            var positions = new List<ProcurementStockPosition>();
            foreach (var balance in inventory.Where(b => b.MaterialId == reservation.MaterialId).OrderByDescending(b => b.Quantity).ThenBy(b => locationCodes[b.LocationId], StringComparer.Ordinal))
            {
                var key = (balance.MaterialId, balance.LocationId);
                var take = Math.Min(needed, remaining[key]);
                if (take <= 0) continue;
                positions.Add(new(locationCodes[balance.LocationId], take));
                remaining[key] -= take; needed -= take;
                if (needed == 0) break;
            }
            ownedPositions[reservation.RequestLineId] = positions;
        }
        var result = new List<ProcurementStockLine>();
        foreach (var line in request.Lines.Where(l => l.Kind == ProcurementLineKind.Material).OrderBy(l => l.SourceLineCode, StringComparer.Ordinal))
        {
            var item = resolved[line.SourceLineCode];
            var positions = ownedPositions.GetValueOrDefault(line.Id) ?? [];
            var needed = line.Quantity - positions.Sum(p => p.Quantity);
            if (item is not null)
                foreach (var balance in inventory.Where(b => b.MaterialId == item.Id).OrderByDescending(b => b.Quantity).ThenBy(b => locationCodes[b.LocationId], StringComparer.Ordinal))
                {
                    var key = (balance.MaterialId, balance.LocationId);
                    var take = Math.Min(needed, remaining[key]);
                    if (take <= 0) continue;
                    positions.Add(new(locationCodes[balance.LocationId], take));
                    remaining[key] -= take; needed -= take;
                    if (needed == 0) break;
                }
            result.Add(new(line.SourceLineCode, line.Description, line.CategoryCode, line.Quantity, line.Quantity - needed, needed)
                { MaterialCode = item?.Code, CatalogMissing = item is null,
                    Positions = positions.GroupBy(p => p.LocationCode).Select(g => new ProcurementStockPosition(g.Key, g.Sum(p => p.Quantity))).ToArray(),
                    StockQuantity = item is null ? 0 : inventory.Where(b => b.MaterialId == item.Id).Sum(b => b.Quantity) });
        }
        return result;
    }
    private async Task<Dictionary<string, MaterialItem?>> ResolveMaterialsAsync(ProcurementRequest request, CancellationToken ct)
    {
        if (!request.Lines.Any(l => l.Kind == ProcurementLineKind.Material)) return new();
        var catalog = await materials.FindAsync(m => m.Status == EntityStatus.Active, ct);
        var unitCatalog = (await units.FindAsync(u => u.Status == EntityStatus.Active, ct)).ToDictionary(u => u.Id);
        var documents = (await store.RequestDocumentsAsync(request.Id, ct)).Where(d => d.Status is not (MaterialDocumentStatus.Cancelled or MaterialDocumentStatus.Rejected)).ToArray();
        var referenced = documents.Where(d => d.Kind is MaterialDocumentKind.Receipt or MaterialDocumentKind.Issue).SelectMany(d => d.Lines).ToLookup(l => l.SourceLineCode);
        var mapped = (await requestEvents.FindAsync(e => e.RequestId == request.Id && e.Action == "CATALOG_RESOLVED" && e.Payload != null, ct))
            .OrderBy(e => e.OccurredAt).Select(e => ProcurementJson.Read<RequestCatalogBinding>(e.Payload!))
            .Where(b => b.MaterialCode is not null).GroupBy(b => b.SourceLineCode).ToDictionary(g => g.Key, g => g.Last().MaterialCode);
        var result = new Dictionary<string, MaterialItem?>();
        foreach (var line in request.Lines.Where(l => l.Kind == ProcurementLineKind.Material))
        {
            var referencedIds = referenced[line.SourceLineCode].Select(l => l.MaterialId).Distinct().ToArray();
            var mappedCode = mapped.GetValueOrDefault(line.SourceLineCode);
            var sourceCodeMatch = catalog.Any(m => string.Equals(m.Code, line.CategoryCode, StringComparison.OrdinalIgnoreCase));
            var descriptionCodeMatch = catalog.Any(m => string.Equals(m.Code, line.Description.Trim(), StringComparison.OrdinalIgnoreCase));
            var candidates = catalog.Where(m => unitCatalog.TryGetValue(m.UnitId, out var unit)
                && (string.Equals(line.Unit.Trim(), unit.Code, StringComparison.OrdinalIgnoreCase) || string.Equals(line.Unit.Trim(), unit.Name, StringComparison.OrdinalIgnoreCase))
                && (mappedCode is not null ? m.Code == mappedCode : referencedIds.Length > 0 ? referencedIds.Contains(m.Id)
                    : sourceCodeMatch ? string.Equals(m.Code, line.CategoryCode, StringComparison.OrdinalIgnoreCase)
                        : descriptionCodeMatch ? string.Equals(m.Code, line.Description.Trim(), StringComparison.OrdinalIgnoreCase)
                        : string.Equals(m.Name, line.Description.Trim(), StringComparison.OrdinalIgnoreCase))).ToArray();
            var item = candidates.Length == 1 ? candidates[0] : null;
            result[line.SourceLineCode] = item;
        }
        return result;
    }
    public async Task<IReadOnlyDictionary<string, string?>> RequestCatalogsAsync(ProcurementRequest request, CancellationToken ct)
        => (await ResolveMaterialsAsync(request, ct)).ToDictionary(p => p.Key, p => p.Value?.Code);
    public async Task RequireServiceReconciledAsync(ServiceOrder order, IReadOnlyList<Guid> deviceIds, CancellationToken ct)
        => await ReconcileAsync(order.Id, deviceIds, ct);
    private async Task ReconcileAsync(Guid serviceId, IReadOnlyList<Guid>? deviceIds, CancellationToken ct)
    {
        var docs = await store.ServiceDocumentsAsync(serviceId, ct);
        foreach (var doc in docs.Where(d => d.Status is not (MaterialDocumentStatus.Cancelled or MaterialDocumentStatus.Rejected)))
        {
            var lines = doc.Lines.Where(l => deviceIds is null || l.DeviceId == null || deviceIds.Contains(l.DeviceId.Value)).ToArray();
            if (lines.Length == 0) continue;
            if (doc.Status != MaterialDocumentStatus.Completed) throw MaterialErrors.Conflict("MATERIAL_RECONCILIATION_REQUIRED", "Complete or cancel all related material documents before closing this work.");
            if (doc.Kind == MaterialDocumentKind.Issue && doc.ProcurementRequestId is null)
                foreach (var line in lines)
                    if (await store.UsedAsync(line.Id, null, ct) + await store.ReturnedAsync(line.Id, MaterialDocumentKind.ReturnUnused, ct) != line.Quantity)
                        throw MaterialErrors.Conflict("MATERIAL_RECONCILIATION_REQUIRED", "Issued materials must be fully reconciled as used or returned unused before closing this work.");
        }
        foreach (var change in await store.ActiveChangesAsync(serviceId, null, ct))
        {
            if (deviceIds is not null && !deviceIds.Contains(change.DeviceId)) continue;
            foreach (var part in change.Removed.Where(r => r.Disposition == RemovedDisposition.ReturnToStock))
                if (await store.RecoveredAsync(part.Id, ct) != part.Quantity) throw MaterialErrors.Conflict("MATERIAL_RECOVERY_REQUIRED", "Receive all removed parts marked for return to stock before closing the work.");
        }
    }
    public async Task ValidateServiceResultsAsync(ServiceOrder order, IReadOnlyList<ServiceOrderItem> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            var existing = await store.ActiveChangesAsync(order.Id, item.DeviceId, ct);
            if (item.ExecutionStatus == ServiceItemStatus.NotExecuted && existing.Count > 0) throw MaterialErrors.Invalid("Equipment interventions already recorded; the result cannot be NotExecuted.");
        }
    }
    public async Task<IReadOnlyList<RequestDocumentDto>> RequestDocumentsAsync(ProcurementRequest request, CancellationToken ct)
        => (await store.RequestDocumentsAsync(request.Id, ct)).Select(d => new RequestDocumentDto(
            d.Kind == MaterialDocumentKind.Receipt ? RequestDocumentKind.MaterialReceipt : d.Kind == MaterialDocumentKind.Issue ? RequestDocumentKind.MaterialIssue : RequestDocumentKind.MaterialReturn,
            d.Code, d.Status.ToString(), d.PostedAt != null, d.Status is not (MaterialDocumentStatus.Completed or MaterialDocumentStatus.Cancelled or MaterialDocumentStatus.Rejected), [],
            d.Lines.Select(l => new RequestMaterialBinding(l.SourceLineCode, l.MaterialCodeSnapshot, l.Quantity, l.UnitNameSnapshot)).ToArray())).ToArray();
    public async Task RequireRequestReadyAsync(ProcurementRequest request, CancellationToken ct)
    {
        var lines = request.Lines.Where(l => l.Kind == ProcurementLineKind.Material).ToArray();
        if (lines.Length == 0) return;
        var issue = (await store.RequestDocumentsAsync(request.Id, ct)).SingleOrDefault(d => d.Kind == MaterialDocumentKind.Issue && d.Status == MaterialDocumentStatus.Completed)
            ?? throw MaterialErrors.Conflict("SOURCE_REQUEST_INCOMPLETE", "Complete the material issue before closing this request.");
        foreach (var line in lines)
            if (issue.Lines.Where(l => l.SourceLineCode == line.SourceLineCode).Sum(l => l.Quantity) != line.Quantity) throw MaterialErrors.Conflict("SOURCE_REQUEST_INCOMPLETE", "All material request lines must be delivered in full.");
    }
}

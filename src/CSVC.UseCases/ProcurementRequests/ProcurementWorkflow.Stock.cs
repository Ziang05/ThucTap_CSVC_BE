using CSVC.Core.ProcurementRequests;
using CSVC.Core.Common;

namespace CSVC.UseCases.ProcurementRequests;

public sealed partial class ProcurementWorkflow
{
    private async Task<string?> CategoryAsync(ProcurementRequestLine line, CancellationToken ct)
    {
        if (line.CategoryCode is { } code && await uow.DeviceCategories.ExistsAsync(c => c.DisplayCode == code && c.Status == EntityStatus.Active, ct)) return code;
        var name = line.Description.Trim().ToUpperInvariant();
        var matches = await uow.DeviceCategories.FindAsync(c => c.Status == EntityStatus.Active && c.Name.ToUpper() == name, ct);
        return matches.Count == 1 ? matches.Single().DisplayCode : null;
    }

    public async Task<IReadOnlyList<ProcurementLineDto>> LinesAsync(ProcurementRequest request, CancellationToken ct)
    {
        var result = new List<ProcurementLineDto>();
        var materials = await materialWorkflow.RequestCatalogsAsync(request, ct);
        foreach (var line in request.Lines.OrderBy(l => l.SourceLineCode))
        {
            var category = request.RequestType == ProcurementRequestType.Purchase && line.Kind == ProcurementLineKind.Equipment ? await CategoryAsync(line, ct) : line.CategoryCode;
            result.Add(new(line.SourceLineCode, line.Kind, line.Description, line.Quantity, line.Unit, category, line.DeviceCode, line.DamageReportCode, line.Specialization)
                { CatalogMissing = line.Kind == ProcurementLineKind.Equipment ? category is null : line.Kind == ProcurementLineKind.Material && materials.GetValueOrDefault(line.SourceLineCode) is null,
                    MaterialCode = line.Kind == ProcurementLineKind.Material ? materials.GetValueOrDefault(line.SourceLineCode) : null,
                    TaskCode = request.ParentRequestId is not null ? request.DisplayCode : request.Tasks.FirstOrDefault(t => t.Lines.Any(l => l.SourceLineCode == line.SourceLineCode))?.DisplayCode });
        }
        return result;
    }

    public async Task<ProcurementStock> StockAsync(ProcurementRequest request, CancellationToken ct)
    {
        var departmentId = await equipment.RequireConfiguredAsync(ct);
        var stock = new Dictionary<string, int>(await uow.Devices.AvailableStockByCategoryAsync(departmentId, ct));
        var remaining = new Dictionary<string, int>(stock, StringComparer.OrdinalIgnoreCase);
        var ownedByLine = new Dictionary<Guid, int>();
        var reservations = await stockReservations.FindAsync(r => r.RequestId == request.Id, ct);
        foreach (var reservation in reservations.Where(r => r.DeviceId != null && r.ConsumedQuantity == 0))
        {
            var device = (await uow.Devices.GetByIdAsync(reservation.DeviceId!.Value, ct))!;
            if (!await uow.DeviceOperationHolds.IsOwnedByAsync(device.DeviceCode, CSVC.Core.Devices.DeviceOperationKind.Procurement, request.Id, ct)) continue;
            var category = (await uow.DeviceCategories.GetByIdAsync(device.CategoryId, ct))!;
            stock[category.DisplayCode] = stock.GetValueOrDefault(category.DisplayCode) + 1;
            ownedByLine[reservation.RequestLineId] = ownedByLine.GetValueOrDefault(reservation.RequestLineId) + 1;
        }
        var result = new List<ProcurementStockLine>();
        // Each device may satisfy only one source line.
        foreach (var line in (await LinesAsync(request, ct)).Where(l => l.Kind == ProcurementLineKind.Equipment)
            .OrderBy(l => l.CategoryCode is null).ThenBy(l => l.SourceLineCode, StringComparer.Ordinal))
        {
            var required = checked((int)line.Quantity);
            var owned = ownedByLine.GetValueOrDefault(request.Lines.Single(l => l.SourceLineCode == line.SourceLineCode).Id);
            var available = line.CategoryCode is { } category ? remaining.GetValueOrDefault(category) + owned : 0;
            var used = Math.Min(required, available);
            if (line.CategoryCode is { } code) remaining[code] = available - used;
            else
            {
                var needed = used;
                foreach (var key in remaining.Keys.Order(StringComparer.Ordinal).ToArray())
                {
                    var take = Math.Min(needed, remaining[key]);
                    remaining[key] -= take; needed -= take;
                    if (needed == 0) break;
                }
            }
            result.Add(new(line.SourceLineCode, line.Description, line.CategoryCode, required, used, required - used)
                { StockQuantity = line.CategoryCode is { } categoryCode ? stock.GetValueOrDefault(categoryCode) : 0, CatalogMissing = line.CatalogMissing });
        }
        IReadOnlyList<ProcurementStockLine> materialLines = request.Lines.Any(l => l.Kind == ProcurementLineKind.Material)
            ? await materialWorkflow.RequestStockAsync(request, departmentId, ct) : [];
        var documents = await DocumentsAsync(request, ct);
        async Task<ProcurementStockLine> Quantities(ProcurementStockLine row, bool material)
        {
            var line = request.Lines.Single(l => l.SourceLineCode == row.SourceLineCode);
            var received = material
                ? documents.Where(d => d.Kind == RequestDocumentKind.MaterialReceipt && d.Status == "Completed").SelectMany(d => d.MaterialBindings ?? []).Where(b => b.SourceLineCode == line.SourceLineCode).Sum(b => b.Quantity)
                : documents.Where(d => d.Kind == RequestDocumentKind.Receipt && d.Status == "Completed").SelectMany(d => d.Bindings).Count(b => b.SourceLineCode == line.SourceLineCode);
            var target = line.Quantity - line.StockFulfillmentQuantity;
            var remainingPurchase = Math.Max(target - received, 0);
            var selected = new List<string>();
            foreach (var reservation in reservations.Where(r => r.RequestLineId == line.Id && r.DeviceId != null))
                selected.Add((await uow.Devices.GetByIdAsync(reservation.DeviceId!.Value, ct))!.DeviceCode);
            return row with { StockFulfillmentQuantity = line.StockFulfillmentQuantity, PurchaseTargetQuantity = target,
                ReceivedQuantity = received, RemainingPurchaseQuantity = remainingPurchase, SelectedDeviceCodes = selected,
                MissingQuantity = request.StockPlanConfirmedAt is null ? row.MissingQuantity : remainingPurchase };
        }
        for (var i = 0; i < result.Count; i++) result[i] = await Quantities(result[i], false);
        var materialsWithQuantities = new List<ProcurementStockLine>();
        foreach (var row in materialLines) materialsWithQuantities.Add(await Quantities(row, true));
        materialLines = materialsWithQuantities;
        var equipmentAllocated = documents.Any(d => d.Kind is RequestDocumentKind.Allocation or RequestDocumentKind.InternalUse && (d.Open || d.Executed));
        var materialsAllocated = documents.Any(d => d.Kind == RequestDocumentKind.MaterialIssue && (d.Open || d.Executed));
        var equipmentReady = equipmentAllocated || result.All(line => !line.CatalogMissing && line.MissingQuantity == 0 && line.AvailableQuantity >= line.RequiredQuantity);
        var materialsReady = materialsAllocated || materialLines.All(line => !line.CatalogMissing && line.MissingQuantity == 0 && line.AvailableQuantity >= line.RequiredQuantity);
        var rows = result.Count == 0 ? materialLines : result.OrderBy(line => line.SourceLineCode, StringComparer.Ordinal).ToArray();
        var catalogsReady = result.Concat(materialLines).All(line => !line.CatalogMissing);
        return new(catalogsReady && equipmentReady && materialsReady, rows)
            { HasFulfillmentPlan = request.StockPlanConfirmedAt is not null, MaterialLines = materialLines, CanAllocateEquipment = equipmentReady, CanAllocateMaterials = materialsReady };
    }
}

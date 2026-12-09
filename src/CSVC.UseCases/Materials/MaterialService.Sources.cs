using CSVC.Core.Materials;
using CSVC.Core.ProcurementRequests;

namespace CSVC.UseCases.Materials;

public sealed partial class MaterialService
{
    private async Task ValidateSourceAsync(MaterialDocument doc, MaterialActor actor, CancellationToken ct)
    {
        if (doc.ProcurementRequestId is not { } requestId) return;
        var record = (await requestRecords.GetByIdAsync(requestId, ct))!;
        var request = (await requests.GetAsync(record.DisplayCode, false, ct))!;
        if (request.RequiresReview || request.MappingIssue is not null || request.Status is ProcurementRequestStatus.Cancelled or ProcurementRequestStatus.Completed)
            throw MaterialErrors.Conflict("SOURCE_REQUEST_NOT_READY", "Resolve the source request before posting materials.");
        if (doc.Kind is not (MaterialDocumentKind.Receipt or MaterialDocumentKind.Issue)) throw MaterialErrors.Invalid("Purchase request links are supported on material receipt and issue documents.");
        if (request.RequestType != ProcurementRequestType.Purchase) throw MaterialErrors.Invalid("Repair material issues must link to the repair work task instead.");
        if (request.Lines.Any(l => l.Kind == ProcurementLineKind.Service)) throw MaterialErrors.Invalid("Standalone services need their own fulfillment evidence.");
        var requested = request.Lines.Where(l => l.Kind == ProcurementLineKind.Material).ToArray();
        if (requested.Length == 0) throw MaterialErrors.Invalid("The source request has no material lines.");
        var stock = await procurement.StockAsync(request, ct);
        foreach (var line in doc.Lines)
        {
            var source = requested.SingleOrDefault(l => l.SourceLineCode == Code(line.SourceLineCode)) ?? throw MaterialErrors.Invalid("Link each material to a material source line.");
            if (!string.Equals(source.Unit.Trim(), line.UnitCodeSnapshot, StringComparison.OrdinalIgnoreCase) && !string.Equals(source.Unit.Trim(), line.UnitNameSnapshot, StringComparison.OrdinalIgnoreCase))
                throw MaterialErrors.Invalid("Source and inventory units must match; convert or correct the source unit explicitly.");
            line.SourceLineCode = source.SourceLineCode;
            line.ProcurementRequestLineId = source.Id;
            var catalog = stock.MaterialLines.Single(l => l.SourceLineCode == source.SourceLineCode);
            if (!catalog.CatalogMissing && catalog.MaterialCode != line.MaterialCodeSnapshot)
                throw MaterialErrors.Invalid("The selected material differs from the resolved source catalog.");
        }
        var existing = (await store.RequestDocumentsAsync(requestId, ct)).Where(d => d.Id != doc.Id && d.Status is not (MaterialDocumentStatus.Cancelled or MaterialDocumentStatus.Rejected)).ToArray();
        var receipts = existing.Where(d => d.Kind == MaterialDocumentKind.Receipt).ToArray();
        if (existing.Any(d => d.Kind == doc.Kind && (doc.Kind != MaterialDocumentKind.Receipt || d.Status != MaterialDocumentStatus.Completed)))
            throw MaterialErrors.Conflict("SOURCE_DOCUMENT_ALREADY_EXISTS", "Finish the existing material document before creating another.");
        if (doc.Kind == MaterialDocumentKind.Receipt
            && request.Status != ProcurementRequestStatus.TrackingPurchase
            && !await requestEvents.ExistsAsync(e => e.RequestId == request.Id && e.Action == "PURCHASE_TRACKING_STARTED", ct))
            throw MaterialErrors.Conflict("PURCHASE_TRACKING_REQUIRED", "Start purchase tracking before creating the material receipt.");
        foreach (var source in requested)
        {
            var amount = doc.Lines.Where(l => l.SourceLineCode == source.SourceLineCode).Sum(l => l.Quantity);
            var previouslyReceived = receipts.SelectMany(r => r.Lines).Where(l => l.SourceLineCode == source.SourceLineCode).Sum(l => l.Quantity);
            if (doc.Kind == MaterialDocumentKind.Issue ? amount != source.Quantity : amount + previouslyReceived > source.Quantity - (request.StockPlanConfirmedAt is null ? 0 : source.StockFulfillmentQuantity))
                throw MaterialErrors.Invalid("Issue every requested material in full; receipts may cover only missing stock.");
        }
        if (doc.Kind == MaterialDocumentKind.Issue)
        {
            if (stock.Lines.Concat(stock.MaterialLines).Any(l => l.CatalogMissing))
                throw MaterialErrors.Conflict("SOURCE_CATALOG_REQUIRED", "Resolve every catalog before allocating the request.");
            if (!stock.CanAllocate) throw MaterialErrors.Conflict("MATERIAL_INSUFFICIENT_STOCK", "The warehouse must fulfill the entire request before allocation.");
            var target = await uow.Departments.FirstOrDefaultAsync(d => d.Code == request.RequestingDepartmentCode, ct) ?? throw MaterialErrors.Missing();
            if (doc.TargetDepartmentId is not null && doc.TargetDepartmentId != target.Id) throw MaterialErrors.Invalid("Material issue must serve the requesting department.");
            doc.TargetDepartmentId = target.Id;
            if (receipts.Any(r => r.Status != MaterialDocumentStatus.Completed))
                throw MaterialErrors.Conflict("SOURCE_RECEIPT_NOT_COMPLETED", "Receive materials into QTTB before allocation.");
            foreach (var group in receipts.SelectMany(r => r.Lines).GroupBy(l => (l.SourceLineCode, l.MaterialId)))
                if (doc.Lines.Where(l => l.SourceLineCode == group.Key.SourceLineCode && l.MaterialId == group.Key.MaterialId).Sum(l => l.Quantity) < group.Sum(l => l.Quantity))
                    throw MaterialErrors.Invalid("Allocate every material received for the source request.");
            foreach (var group in doc.Lines.GroupBy(l => (l.MaterialId, l.LocationId)))
            {
                var available = (await store.BalanceAsync(group.Key.MaterialId, group.Key.LocationId, ct))?.Quantity ?? 0;
                if (available < group.Sum(l => l.Quantity))
                    throw MaterialErrors.Conflict("MATERIAL_INSUFFICIENT_STOCK", "The warehouse cannot fulfill all selected materials.");
            }
        }
        else if (existing.Any(d => d.Kind == MaterialDocumentKind.Issue)) throw MaterialErrors.Invalid("Prepare incoming materials before creating the issue.");
    }
    private async Task ValidateMaterialReceiptAsync(MaterialDocument doc, MaterialAction input, CancellationToken ct)
    {
        var record = (await requestRecords.GetByIdAsync(doc.ProcurementRequestId!.Value, ct))!;
        var request = (await requests.GetAsync(record.DisplayCode, false, ct))!;
        if (request.RequiresReview || request.MappingIssue is not null || request.Status is ProcurementRequestStatus.Completed or ProcurementRequestStatus.Cancelled)
            throw MaterialErrors.Invalid("The source request is not ready for handover.");
        if (input.Devices.Count > 0)
            throw MaterialErrors.Invalid("Confirm equipment separately from the equipment allocation. This operation only receives materials.");
    }
}

using CSVC.Core.Materials;
using CSVC.Core.ProcurementRequests;
using CSVC.UseCases.DeviceTransfers.DTOs;
using CSVC.UseCases.Devices.DTOs;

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
        foreach (var line in doc.Lines)
        {
            var source = requested.SingleOrDefault(l => l.SourceLineCode == Code(line.SourceLineCode)) ?? throw MaterialErrors.Invalid("Link each material to a material source line.");
            if (!string.Equals(source.Unit.Trim(), line.UnitCodeSnapshot, StringComparison.OrdinalIgnoreCase) && !string.Equals(source.Unit.Trim(), line.UnitNameSnapshot, StringComparison.OrdinalIgnoreCase))
                throw MaterialErrors.Invalid("Source and inventory units must match; convert or correct the source unit explicitly.");
            line.SourceLineCode = source.SourceLineCode;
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
            if (doc.Kind == MaterialDocumentKind.Issue ? amount != source.Quantity : amount + previouslyReceived > source.Quantity)
                throw MaterialErrors.Invalid("Issue every requested material in full; receipts may cover only missing stock.");
        }
        if (doc.Kind == MaterialDocumentKind.Issue)
        {
            var target = await uow.Departments.FirstOrDefaultAsync(d => d.Code == request.RequestingDepartmentCode, ct) ?? throw MaterialErrors.Missing();
            if (doc.TargetDepartmentId is not null && doc.TargetDepartmentId != target.Id) throw MaterialErrors.Invalid("Material issue must serve the requesting department.");
            doc.TargetDepartmentId = target.Id;
            if (receipts.Any(r => r.Status != MaterialDocumentStatus.Completed))
                throw MaterialErrors.Conflict("SOURCE_RECEIPT_NOT_COMPLETED", "Receive materials into QTTB before allocation.");
            if (!request.Lines.Any(l => l.Kind == ProcurementLineKind.Equipment) && receipts.Length == 0 && request.Status == ProcurementRequestStatus.TrackingPurchase)
                throw MaterialErrors.Conflict("SOURCE_RECEIPT_NOT_COMPLETED", "Receive the tracked purchase into QTTB before allocation.");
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
    private async Task CompleteCombinedDeliveryAsync(MaterialDocument doc, MaterialAction input, MaterialActor actor, CancellationToken ct)
    {
        var requestId = doc.ProcurementRequestId!.Value;
        var record = (await requestRecords.GetByIdAsync(requestId, ct))!;
        var request = (await requests.GetAsync(record.DisplayCode, false, ct))!;
        if (request.RequiresReview || request.MappingIssue is not null || request.Status is ProcurementRequestStatus.Completed or ProcurementRequestStatus.Cancelled) throw MaterialErrors.Invalid("The source request is not ready for handover.");
        var detail = await DetailAsync(doc, actor, ct);
        if (detail.EquipmentRequirements.Count == 0)
        {
            if (input.Devices.Count > 0) throw MaterialErrors.Invalid("No equipment belongs to this material delivery.");
            return;
        }
        if (input.Devices.Count == 0 || input.Devices.Select(d => Code(d.DeviceCode)).Distinct().Count() != input.Devices.Count) throw MaterialErrors.Invalid("Confirm every equipment item in this combined delivery exactly once.");
        deliveryScope.RequestId = requestId;
        try
        {
            if (detail.CombinedInternalUse)
            {
                var responsible = doc.TargetResponsibleAccountId is { } id ? (await uow.Accounts.GetByIdAsync(id, ct))!.AccountCode : actor.AccountCode;
                await deviceService.PutIntoUseBatchAsync(new PutDeviceIntoUseBatchRequest { SourceRequestCode = request.DisplayCode,
                    Items = input.Devices.Select(d => new PutDeviceIntoUseItem { DeviceCode = d.DeviceCode, SourceLineCode = d.SourceLineCode ?? "", ResponsibleAccountCode = responsible, Notes = d.Note }).ToList() }, ct);
            }
            else
            {
                if (detail.CombinedTransferCode is null) throw MaterialErrors.Conflict("SOURCE_REQUEST_INCOMPLETE", "Prepare and approve the equipment allocation before confirming this delivery.");
                var transfer = (await uow.DeviceTransfers.FirstOrDefaultAsync(t => t.TransferCode == detail.CombinedTransferCode, ct))!;
                await transferService.HandoverCompleteAsync(transfer.TransferCode, new TransferHandoverRequest { Version = transfer.Version,
                    Items = input.Devices.Select(d => new TransferHandoverItemRequest { DeviceCode = d.DeviceCode, Condition = d.Condition, Note = d.Note }).ToList() }, ct);
            }
        }
        finally { deliveryScope.RequestId = null; }
    }
}

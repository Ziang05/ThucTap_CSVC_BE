using System.Text.Json;
using System.Text.Json.Serialization;
using CSVC.Core.Common;
using CSVC.Core.DeviceReceipts;
using CSVC.Core.DeviceTransfers;
using CSVC.Core.ProcurementRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Exceptions;
using CSVC.UseCases.Settings;

namespace CSVC.UseCases.ProcurementRequests;

public static class ProcurementJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)!;
}

public sealed partial class ProcurementWorkflow(IProcurementRequestRepository requests, IRepository<ProcurementDocumentLink> links,
    IRepository<ProcurementRequestEvent> events, IUnitOfWork uow, IServiceOrderRepository services,
    IEquipmentDepartmentPolicy equipment, TimeProvider clock,
    CSVC.UseCases.Materials.IMaterialWorkflow materialWorkflow,
    IRepository<ProcurementRequest> requestRecords, IRequestAssignmentPolicy assignment,
    IRepository<ProcurementStockReservation> stockReservations,
    IRepository<CSVC.Core.Materials.MaterialBalance> materialBalances,
    IRepository<CSVC.Core.Materials.MaterialLocation> materialLocations,
    IRepository<CSVC.Core.Materials.MaterialWarehouse> materialWarehouses) : IProcurementWorkflow
{
    public async Task AttachAsync(string? sourceCode, RequestDocumentKind kind, string documentCode, Guid departmentId,
        IReadOnlyList<RequestDeviceBinding> inputs, Guid actorId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceCode))
        {
            if (inputs.Any(i => !string.IsNullOrWhiteSpace(i.SourceLineCode))) throw Invalid("Source line codes require a sourceRequestCode.");
            return;
        }
        await assignment.RequireAsync(sourceCode, actorId, ct);
        var request = await requests.GetAsync(sourceCode, true, ct) ?? throw new UseCaseException(FailureKind.NotFound, "SOURCE_REQUEST_NOT_FOUND", "The source request does not exist.");
        if (request.Status is ProcurementRequestStatus.Completed or ProcurementRequestStatus.Cancelled || request.RequiresReview || request.MappingIssue is not null)
            throw Conflict("SOURCE_REQUEST_NOT_READY", "Resolve the source request before creating documents.");
        if (!await uow.Departments.ExistsAsync(d => (kind == RequestDocumentKind.Repair || d.Id == departmentId) && d.Code == request.RequestingDepartmentCode && d.Status == EntityStatus.Active, ct))
            throw Invalid("The document must serve the source requesting department.");
        if ((kind == RequestDocumentKind.Repair) != (request.RequestType == ProcurementRequestType.Repair)) throw Invalid("Document type does not match the source request.");
        if (kind == RequestDocumentKind.Receipt && request.Status != ProcurementRequestStatus.TrackingPurchase
            && !await events.ExistsAsync(e => e.RequestId == request.Id && e.Action == "PURCHASE_TRACKING_STARTED", ct))
            throw Conflict("PURCHASE_TRACKING_REQUIRED", "Confirm purchase tracking before creating a receipt for this request.");
        var documents = await DocumentsAsync(request, ct);
        if (documents.Any(d => d.Kind == kind && (d.Open || d.Executed) && !(kind == RequestDocumentKind.Receipt && d.Status == "Completed")))
            throw Conflict("SOURCE_DOCUMENT_ALREADY_EXISTS", "Finish the existing document or cancel its draft before creating a replacement.");
        var bindings = inputs.Select(i => i with { SourceLineCode = BusinessCode.Normalize(i.SourceLineCode) ?? "", DeviceCode = BusinessCode.Normalize(i.DeviceCode) ?? "", CategoryCode = BusinessCode.Normalize(i.CategoryCode), DamageReportCode = BusinessCode.Normalize(i.DamageReportCode) }).ToArray();
        if (bindings.Length == 0 || bindings.Select(b => b.DeviceCode).Distinct().Count() != bindings.Length) throw Invalid("Each device must be linked exactly once.");
        foreach (var line in request.Lines.Where(l => request.RequestType == ProcurementRequestType.Purchase && l.Kind == ProcurementLineKind.Equipment))
        {
            var category = await CategoryAsync(line, ct);
            var selected = bindings.Where(b => b.SourceLineCode == line.SourceLineCode).ToArray();
            if (category is null && selected.Length > 0)
            {
                if (kind != RequestDocumentKind.Receipt) throw Conflict("SOURCE_CATALOG_REQUIRED", "Create or select the device category when preparing the first receipt.");
                var codes = selected.Select(b => b.CategoryCode).Distinct().ToArray();
                if (codes.Length != 1 || codes[0] is not { } selectedCategory || !await uow.DeviceCategories.ExistsAsync(c => c.DisplayCode == selectedCategory && c.Status == EntityStatus.Active, ct))
                    throw Invalid("Select one active device category for each source line.");
                category = selectedCategory;
                await events.AddAsync(new ProcurementRequestEvent { RequestId = request.Id, Action = "CATALOG_RESOLVED", Outcome = "Resolved",
                    Payload = ProcurementJson.Write(new { line.SourceLineCode, sourceCategoryCode = line.CategoryCode, categoryCode = category }),
                    ActorAccountId = actorId, OccurredAt = clock.GetUtcNow() }, ct);
            }
            if (category is not null) line.CategoryCode = category;
        }
        foreach (var binding in bindings)
        {
            var line = request.Lines.SingleOrDefault(l => l.SourceLineCode == binding.SourceLineCode) ?? throw Invalid("Every item needs a valid sourceLineCode.");
            if (line.Kind != ProcurementLineKind.Equipment) throw Invalid("Equipment documents cannot represent consumable materials or standalone services.");
            if (kind == RequestDocumentKind.Repair && line.DeviceCode != binding.DeviceCode) throw Invalid("Repair must reference the source device.");
            if (kind == RequestDocumentKind.Repair && line.DamageReportCode is not null && line.DamageReportCode != binding.DamageReportCode) throw Invalid("Retain the damage report referenced by the source repair line.");
            if (line.CategoryCode is not null && binding.CategoryCode is not null && line.CategoryCode != binding.CategoryCode) throw Invalid("Device category does not match the source line.");
        }
        foreach (var line in request.Lines.Where(l => l.Kind == ProcurementLineKind.Equipment))
        {
            var count = bindings.Count(b => b.SourceLineCode == line.SourceLineCode);
            var previouslyReceived = documents.Where(d => d.Kind == RequestDocumentKind.Receipt && d.Executed)
                .SelectMany(d => d.Bindings).Count(b => b.SourceLineCode == line.SourceLineCode);
            if (kind == RequestDocumentKind.Receipt ? count + previouslyReceived > line.Quantity - (request.StockPlanConfirmedAt is null ? 0 : line.StockFulfillmentQuantity) : count != line.Quantity)
                throw Invalid("The receipt may cover the missing stock; allocation and repair must cover the entire request at once.");
        }
        if (kind == RequestDocumentKind.Receipt && documents.Any(d => (d.Kind == RequestDocumentKind.Allocation || d.Kind == RequestDocumentKind.InternalUse) && (d.Open || d.Executed)))
            throw Conflict("SOURCE_ALLOCATION_ALREADY_STARTED", "Prepare all incoming goods before creating the allocation.");
        if (kind is RequestDocumentKind.Allocation or RequestDocumentKind.InternalUse)
        {
            if (request.StockPlanConfirmedAt is not null)
            {
                var reservedIds = (await stockReservations.FindAsync(r => r.RequestId == request.Id && r.DeviceId != null, ct)).Select(r => r.DeviceId).ToArray();
                var stockCodes = (await uow.Devices.FindAsync(d => reservedIds.Contains(d.Id), ct)).Select(d => d.DeviceCode).ToHashSet();
                var receivedCodes = documents.Where(d => d.Kind == RequestDocumentKind.Receipt && d.Status == "Completed").SelectMany(d => d.Bindings).Select(b => b.DeviceCode).ToHashSet();
                if (bindings.Any(b => !stockCodes.Contains(b.DeviceCode) && !receivedCodes.Contains(b.DeviceCode)))
                    throw Invalid("Allocate only the selected stock fulfillment and the equipment received for this task.");
            }
            if (documents.Any(d => d.Kind is RequestDocumentKind.Allocation or RequestDocumentKind.InternalUse && (d.Open || d.Executed)))
                throw Conflict("SOURCE_DOCUMENT_ALREADY_EXISTS", "The request already has an allocation or internal-use record.");
            var receipts = documents.Where(d => d.Kind == RequestDocumentKind.Receipt && (d.Open || d.Executed)).ToArray();
            if (receipts.Any(d => d.Open)) throw Conflict("SOURCE_RECEIPT_NOT_COMPLETED", "Receive the purchase into QTTB first.");
            if (receipts.SelectMany(d => d.Bindings).Any(b => !bindings.Any(i => i.DeviceCode == b.DeviceCode && i.SourceLineCode == b.SourceLineCode)))
                throw Invalid("Allocate every device received for this source request.");
            var equipmentId = await equipment.RequireConfiguredAsync(ct);
            var codes = bindings.Select(b => b.DeviceCode).ToArray();
            var selected = await uow.Devices.FindAsync(d => codes.Contains(d.DeviceCode), ct);
            if (selected.Count != codes.Length || selected.Any(d => d.DepartmentId != equipmentId || d.Quantity != 1 || d.UseState != CSVC.Core.Devices.DeviceUseState.InStorage))
                throw Invalid("Allocate only received devices currently in QTTB storage.");
            var stock = await StockAsync(request, ct);
            if (stock.Lines.Concat(stock.MaterialLines).Any(l => l.CatalogMissing))
                throw Conflict("SOURCE_CATALOG_REQUIRED", "Resolve every equipment and material catalog before allocation.");
            if (!stock.CanAllocate) throw Conflict("SOURCE_STOCK_INSUFFICIENT", "The warehouse must fulfill every request line before allocation.");
        }
        await links.AddAsync(new ProcurementDocumentLink { RequestId = request.Id, Kind = kind, DocumentCode = documentCode,
            BindingsJson = ProcurementJson.Write(bindings), LinkedByAccountId = actorId, LinkedAt = clock.GetUtcNow() }, ct);
        request.Version++;
        if (request.RequestType == ProcurementRequestType.Repair && request.Status == ProcurementRequestStatus.Received)
            request.Status = ProcurementRequestStatus.InProgress;
        await events.AddAsync(new ProcurementRequestEvent { RequestId = request.Id, Action = "DOCUMENT_LINKED", Outcome = kind.ToString(),
            Reason = documentCode, ActorAccountId = actorId, OccurredAt = clock.GetUtcNow() }, ct);
        if (request.RequestType == ProcurementRequestType.Purchase) await RefreshPurchaseAsync(request.Id, actorId, ct);
    }

    public async Task PreventLinkedEditAsync(RequestDocumentKind kind, string documentCode, CancellationToken ct)
    {
        if (await links.ExistsAsync(l => l.Kind == kind && l.DocumentCode == documentCode, ct))
            throw Conflict("SOURCE_DOCUMENT_EDIT_FORBIDDEN", "Cancel the draft and create its replacement from the source request to preserve line bindings.");
    }

    public async Task<IReadOnlyList<RequestDocumentDto>> DocumentsAsync(ProcurementRequest request, CancellationToken ct)
    {
        var result = new List<RequestDocumentDto>();
        if (request.Tasks.Count > 0)
        {
            foreach (var task in request.Tasks)
                result.AddRange(await DocumentsAsync((await requests.GetAsync(task.DisplayCode, false, ct))!, ct));
            return result;
        }
        foreach (var link in await links.FindAsync(l => l.RequestId == request.Id, ct))
        {
            if (link.Kind is RequestDocumentKind.MaterialReceipt or RequestDocumentKind.MaterialIssue or RequestDocumentKind.MaterialReturn) continue;
            string status; bool executed, open;
            if (link.Kind == RequestDocumentKind.Receipt)
            {
                var document = await uow.DeviceReceipts.FirstOrDefaultAsync(r => r.ReceiptCode == link.DocumentCode, ct) ?? throw Conflict("SOURCE_DOCUMENT_MISSING", "A linked receipt is missing.");
                status = document.Status.ToString(); executed = document.Status == DeviceReceiptStatus.Completed;
                open = document.Status is DeviceReceiptStatus.PendingApproval or DeviceReceiptStatus.Approved;
            }
            else if (link.Kind == RequestDocumentKind.Allocation)
            {
                var document = await uow.DeviceTransfers.FirstOrDefaultAsync(r => r.TransferCode == link.DocumentCode, ct) ?? throw Conflict("SOURCE_DOCUMENT_MISSING", "A linked allocation is missing.");
                status = document.Status.ToString(); executed = document.Status == DeviceTransferStatus.Completed;
                open = document.Status is DeviceTransferStatus.PendingConfirmation or DeviceTransferStatus.PendingApproval or DeviceTransferStatus.Approved;
            }
            else if (link.Kind == RequestDocumentKind.InternalUse)
            {
                status = "Completed"; executed = true; open = false;
            }
            else
            {
                var document = await services.GetAggregateAsync(link.DocumentCode, false, ct) ?? throw Conflict("SOURCE_DOCUMENT_MISSING", "A linked repair is missing.");
                status = document.Status.ToString(); executed = document.Status is ServiceWorkflowStatus.InProgress or ServiceWorkflowStatus.Completed;
                open = document.Status is ServiceWorkflowStatus.PendingApproval or ServiceWorkflowStatus.InProgress;
            }
            result.Add(new(link.Kind, link.DocumentCode, status, executed, open, ProcurementJson.Read<RequestDeviceBinding[]>(link.BindingsJson)));
        }
        if (request.ServiceEvidenceJson is not null)
            result.Add(new(RequestDocumentKind.ServiceEvidence, request.DisplayCode + "-DV", "Recorded", true, false, []));
        result.AddRange(await materialWorkflow.RequestDocumentsAsync(request, ct));
        return result;
    }
    public async Task RefreshPurchaseForDocumentAsync(RequestDocumentKind kind, string documentCode, Guid actorId, CancellationToken ct)
    {
        foreach (var link in await links.FindAsync(link => link.Kind == kind && link.DocumentCode == documentCode, ct))
            await RefreshPurchaseAsync(link.RequestId, actorId, ct);
    }

    public async Task RefreshPurchaseAsync(Guid requestId, Guid actorId, CancellationToken ct)
    {
        // Flush document changes inside the caller's transaction before deriving the request's progress.
        await uow.CommitAsync(ct);
        var record = await requestRecords.GetByIdAsync(requestId, ct);
        if (record is null || record.Status is ProcurementRequestStatus.Completed or ProcurementRequestStatus.Cancelled) return;
        var request = (await requests.GetAsync(record.DisplayCode, true, ct))!;
        if (request.Tasks.Count > 0) return;
        var documents = await DocumentsAsync(request, ct);
        if (request.StockPlanConfirmedAt is not null) await ReconcileStockReservationsAsync(request, documents, ct);
        if (request.RequestType == ProcurementRequestType.Repair)
        {
            // Current repair requests finish atomically with receiver acceptance.
            // Older requests have no acceptance step and follow the completed repair.
            if (request.WorkflowVersion >= 2 || request.RequiresReview || request.MappingIssue is not null || documents.Any(d => d.Open)) return;
            var repair = documents.SingleOrDefault(d => d.Kind == RequestDocumentKind.Repair && d.Status == "Completed");
            if (repair is null) return;
            var order = (await services.GetAggregateAsync(repair.DocumentCode, false, ct))!;
            if (order.Items.Any(i => i.ExecutionStatus is null or ServiceItemStatus.InProgress)) return;
            request.Status = ProcurementRequestStatus.Completed; request.Version++;
            request.Result = order.Items.All(i => i.ExecutionStatus == ServiceItemStatus.Completed) ? "Success" : "CompletedWithIssues";
            request.ClosedAt = clock.GetUtcNow();
            await events.AddAsync(new ProcurementRequestEvent { RequestId = request.Id, Action = "REQUEST_COMPLETED", Outcome = request.Result,
                ActorAccountId = actorId, OccurredAt = clock.GetUtcNow() }, ct);
            return;
        }
        var hasEquipment = request.Lines.Any(line => line.Kind == ProcurementLineKind.Equipment);
        var hasMaterials = request.Lines.Any(line => line.Kind == ProcurementLineKind.Material);
        if (!hasEquipment && !hasMaterials) return;
        var allocations = documents.Where(document => document.Kind is RequestDocumentKind.Allocation or RequestDocumentKind.InternalUse && (document.Open || document.Executed)).ToArray();
        var materialIssues = documents.Where(document => document.Kind == RequestDocumentKind.MaterialIssue && (document.Open || document.Executed)).ToArray();
        var equipmentReceived = request.Lines.Where(l => l.Kind == ProcurementLineKind.Equipment).All(line => allocations.Where(d => d.Status == "Completed").SelectMany(d => d.Bindings).Count(b => b.SourceLineCode == line.SourceLineCode) == line.Quantity);
        var materialReceived = request.Lines.Where(l => l.Kind == ProcurementLineKind.Material).All(line => materialIssues.Where(d => d.Status == "Completed").SelectMany(d => d.MaterialBindings ?? []).Where(b => b.SourceLineCode == line.SourceLineCode).Sum(b => b.Quantity) == line.Quantity);
        var equipmentHandoverReady = request.Lines.Where(l => l.Kind == ProcurementLineKind.Equipment).All(line => allocations.Where(d => d.Status is "Approved" or "Completed").SelectMany(d => d.Bindings).Count(b => b.SourceLineCode == line.SourceLineCode) == line.Quantity);
        var materialHandoverReady = request.Lines.Where(l => l.Kind == ProcurementLineKind.Material).All(line => materialIssues.Where(d => d.Executed).SelectMany(d => d.MaterialBindings ?? []).Where(b => b.SourceLineCode == line.SourceLineCode).Sum(b => b.Quantity) == line.Quantity);
        var complete = equipmentReceived && materialReceived && !request.Lines.Any(line => line.Kind == ProcurementLineKind.Service)
            && !documents.Any(document => document.Open) && !request.RequiresReview && request.MappingIssue is null;
        ProcurementRequestStatus next;
        if (complete) next = ProcurementRequestStatus.Completed;
        else if (allocations.Length > 0 || materialIssues.Length > 0)
            next = hasEquipment && hasMaterials && !(equipmentHandoverReady && materialHandoverReady)
                ? ProcurementRequestStatus.AwaitingHandover : ProcurementRequestStatus.AwaitingReceipt;
        else if (documents.Any(document => document.Kind is RequestDocumentKind.Receipt or RequestDocumentKind.MaterialReceipt && document.Status == "Completed")
            || await events.ExistsAsync(e => e.RequestId == request.Id && e.Action == "PURCHASE_TRACKING_STARTED", ct))
        {
            var stock = await StockAsync(request, ct);
            var ready = stock.CanAllocate && stock.MaterialLines.All(line => line.MissingQuantity == 0)
                && !documents.Any(document => document.Kind is RequestDocumentKind.Receipt or RequestDocumentKind.MaterialReceipt && document.Open);
            next = ready ? ProcurementRequestStatus.AwaitingHandover : ProcurementRequestStatus.TrackingPurchase;
        }
        else if (request.Status == ProcurementRequestStatus.TrackingPurchase
            || documents.Any(document => document.Kind is RequestDocumentKind.Receipt or RequestDocumentKind.MaterialReceipt && document.Open)
            || await events.ExistsAsync(entry => entry.RequestId == request.Id && entry.Action == "PURCHASE_TRACKING_STARTED", ct))
            next = ProcurementRequestStatus.TrackingPurchase;
        else next = documents.Any(document => document.Open || document.Executed) ? ProcurementRequestStatus.InProgress : ProcurementRequestStatus.Received;
        if (request.Status == next) return;
        request.Status = next; request.Version++;
        if (complete)
        {
            await materialWorkflow.RequireRequestReadyAsync(request, ct);
            request.Result = "Success"; request.ClosedAt = clock.GetUtcNow();
        }
        await events.AddAsync(new ProcurementRequestEvent { RequestId = request.Id,
            Action = complete ? "REQUEST_COMPLETED" : "PURCHASE_STATUS_CHANGED", Outcome = complete ? "Success" : next.ToString(),
            ActorAccountId = actorId, OccurredAt = clock.GetUtcNow() }, ct);
    }

    public async Task RequireAllocationStockAsync(string allocationCode, CancellationToken ct)
    {
        var allocations = await links.FindAsync(l => l.Kind == RequestDocumentKind.Allocation && l.DocumentCode == allocationCode, ct);
        if (allocations.Count == 0) return;
        foreach (var link in allocations)
        {
            var source = (await requestRecords.GetByIdAsync(link.RequestId, ct))!;
            if (source.RequiresReview || source.MappingIssue is not null || source.Status is ProcurementRequestStatus.Cancelled or ProcurementRequestStatus.Completed)
                throw Conflict("SOURCE_REQUEST_NOT_READY", "Resolve every linked source task before handing over equipment.");
        }
        var bindings = allocations.SelectMany(l => ProcurementJson.Read<RequestDeviceBinding[]>(l.BindingsJson)).ToArray();
        var codes = bindings.Select(binding => binding.DeviceCode).ToArray();
        var departmentId = await equipment.RequireConfiguredAsync(ct);
        var devices = await uow.Devices.FindAsync(device => codes.Contains(device.DeviceCode), ct);
        if (devices.Count != codes.Length || devices.Any(device => device.DepartmentId != departmentId
            || device.Quantity != 1 || device.UseState != CSVC.Core.Devices.DeviceUseState.InStorage))
            throw Conflict("SOURCE_STOCK_CHANGED", "Some requested equipment is no longer in QTTB storage. Allocate the complete request from available stock.");
    }

    private static UseCaseException Invalid(string reason) => new(FailureKind.Validation, "SOURCE_DOCUMENT_INVALID", reason);
    private static UseCaseException Conflict(string code, string reason) => new(FailureKind.Conflict, code, reason);
}

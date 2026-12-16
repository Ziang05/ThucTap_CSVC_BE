using CSVC.UseCases.Devices;
using CSVC.Core.Common;
using CSVC.Core.Devices;
using CSVC.Core.Materials;
using CSVC.Core.ProcurementRequests;
using CSVC.UseCases.DeviceReceipts.DTOs;
using CSVC.UseCases.DeviceTransfers.DTOs;
using CSVC.UseCases.Devices.DTOs;
using CSVC.UseCases.Materials;

namespace CSVC.UseCases.ProcurementRequests;

public sealed partial class ProcurementRequestService
{
    private sealed record SelectedDocumentRow(ProcurementRequest Request, ProcurementRequestLine Line,
        ProcurementDocumentLine Input, ProcurementDocumentPreviewLine Preview);
    private sealed record DocumentScope(Reader Actor, string DepartmentCode, string DepartmentName, Guid DepartmentId,
        bool InternalUse, List<SelectedDocumentRow> Rows);
    private static bool Incoming(ProcurementDocumentKind kind) => kind is ProcurementDocumentKind.EquipmentReceipt or ProcurementDocumentKind.MaterialReceipt;
    private static bool MaterialKind(ProcurementDocumentKind kind) => kind is ProcurementDocumentKind.MaterialReceipt or ProcurementDocumentKind.MaterialIssue;

    public Task<ProcurementDocumentPreview> PreviewDocumentAsync(ProcurementDocumentSelection input, CancellationToken ct)
        => transaction.ExecuteAsync(async token => {
            var scope = await DocumentScopeAsync(input, token);
            return new ProcurementDocumentPreview(scope.DepartmentCode, scope.DepartmentName, scope.InternalUse, scope.Rows.Select(r => r.Preview).ToArray());
        }, ct);

    private async Task<DocumentScope> DocumentScopeAsync(ProcurementDocumentSelection input, CancellationToken ct)
    {
        Validate(input);
        var actor = await ReadActorAsync(ct);
        if (actor.Role != CSVC.Core.Accounts.RoleCodes.EquipmentStaff) throw ForbiddenSource();
        var incoming = Incoming(input.Kind); var material = MaterialKind(input.Kind);
        var expected = material ? ProcurementLineKind.Material : ProcurementLineKind.Equipment;
        var rows = new List<SelectedDocumentRow>();
        var seen = new HashSet<(string, string)>();
        string? departmentCode = null;
        foreach (var group in input.Lines.GroupBy(l => BusinessCode.Normalize(l?.TaskCode)))
        {
            var request = await requests.GetAsync(group.Key ?? "", true, ct) ?? throw Missing();
            RequireVisible(request, actor); await assignment.RequireAsync(request.DisplayCode, actor.Id, ct); RequireStockPurchase(request);
            if (request.RequiresReview || request.MappingIssue is not null || request.StockPlanConfirmedAt is null)
                throw Conflict("SOURCE_REQUEST_NOT_READY", "Confirm the stock plan and resolve the source scope before preparing documents.");
            if (departmentCode is not null && departmentCode != request.RequestingDepartmentCode)
                throw Invalid("Selected lines must have the same receiving department.");
            departmentCode = request.RequestingDepartmentCode;
            var stock = await workflow.StockAsync(request, ct);
            var documents = await workflow.DocumentsAsync(request, ct);
            foreach (var selected in group)
            {
                if (selected is null) throw Invalid("Selection lines cannot be null.");
                Validate(selected);
                if (selected.Version != request.Version) throw Conflict("VERSION_CONFLICT", "A selected task changed. Reload and select its lines again.");
                var code = BusinessCode.Normalize(selected.SourceLineCode) ?? "";
                if (!seen.Add((request.DisplayCode, code))) throw Invalid("Select each task/source line exactly once.");
                var line = request.Lines.SingleOrDefault(l => l.SourceLineCode == code && l.Kind == expected)
                    ?? throw Invalid("All selected lines must match the document kind.");
                var row = (material ? stock.MaterialLines : stock.Lines).Single(l => l.SourceLineCode == code);
                if (row.CatalogMissing) throw Conflict("SOURCE_CATALOG_REQUIRED", "Synchronize each selected catalog before creating documents.");
                bool Covers(RequestDocumentDto doc) => doc.Bindings.Any(b => b.SourceLineCode == code)
                    || (doc.MaterialBindings ?? []).Any(b => b.SourceLineCode == code);
                var outgoingKinds = material ? new[] { RequestDocumentKind.MaterialIssue } : new[] { RequestDocumentKind.Allocation, RequestDocumentKind.InternalUse };
                if (documents.Any(d => Covers(d) && outgoingKinds.Contains(d.Kind) && (d.Open || d.Executed)))
                    throw Conflict("SOURCE_DOCUMENT_ALREADY_EXISTS", "A selected line already has an active or completed allocation.");
                var receiptKind = material ? RequestDocumentKind.MaterialReceipt : RequestDocumentKind.Receipt;
                if (documents.Any(d => d.Kind == receiptKind && d.Open && Covers(d)))
                    throw Conflict("SOURCE_RECEIPT_NOT_COMPLETED", "Complete or cancel the pending receipt for the selected line first.");
                if (!incoming && row.StockFulfillmentQuantity + row.ReceivedQuantity < line.Quantity)
                    throw Conflict("SOURCE_STOCK_INSUFFICIENT", "Each selected line must be fulfilled by its chosen stock and completed receipts.");
                var limit = incoming ? row.RemainingPurchaseQuantity : line.Quantity;
                if (limit <= 0) throw Invalid("A selected line has no remaining quantity for this document.");
                var devices = new List<ProcurementDeviceOption>(); var decimals = 0;
                if (!material && !incoming)
                {
                    var codes = row.SelectedDeviceCodes.Concat(documents.Where(d => d.Kind == RequestDocumentKind.Receipt && d.Status == "Completed")
                        .SelectMany(d => d.Bindings).Where(b => b.SourceLineCode == code).Select(b => b.DeviceCode)).Distinct().ToArray();
                    foreach (var deviceCode in codes)
                    {
                        var device = await uow.Devices.FirstOrDefaultAsync(d => d.DeviceCode == deviceCode, ct) ?? throw Invalid("Selected equipment no longer exists.");
                        DeviceLifecycle.RequireNotDisposed(device.DisposedAt);
                        var category = await uow.DeviceCategories.GetByIdAsync(device.CategoryId, ct);
                        if (device.DepartmentId != await equipment.RequireConfiguredAsync(ct) || device.Quantity != 1 || device.Condition != DeviceCondition.Good || device.UseState != DeviceUseState.InStorage)
                            throw Conflict("SOURCE_STOCK_CHANGED", "Some selected equipment is no longer usable in QTTB storage.");
                        if (category is null || category.DisplayCode != row.CategoryCode || category.Status != EntityStatus.Active)
                            throw Conflict("SOURCE_STOCK_CHANGED", "A selected device no longer matches its source catalog.");
                        var owned = await uow.DeviceOperationHolds.IsOwnedByAsync(device.DeviceCode, DeviceOperationKind.Procurement, request.Id, ct);
                        if ((!owned && await uow.DeviceOperationHolds.ExistsForDeviceAsync(device.Id, ct)) || await serviceHolds.ExistsAsync(h => h.DeviceId == device.Id, ct))
                            throw Conflict("DEVICE_BUSY", "A selected device is controlled by another operation.");
                        devices.Add(new(device.DeviceCode, device.Name, device.SerialNumber, row.CategoryCode!, true));
                    }
                    if (devices.Count != line.Quantity) throw Conflict("SOURCE_STOCK_CHANGED", "The selected line no longer has all its equipment.");
                }
                if (material)
                {
                    var item = await materialCatalog.FirstOrDefaultAsync(m => m.Code == row.MaterialCode, ct) ?? throw Invalid("Material catalog is missing.");
                    var unit = (await materialUnits.GetByIdAsync(item.UnitId, ct))!;
                    decimals = unit.DecimalPlaces;
                    if (!string.Equals(line.Unit.Trim(), unit.Code, StringComparison.OrdinalIgnoreCase) && !string.Equals(line.Unit.Trim(), unit.Name, StringComparison.OrdinalIgnoreCase))
                        throw Invalid("Source and inventory units must match.");
                }
                rows.Add(new(request, line, selected, new(request.DisplayCode, code, request.Version, line.Description, line.Unit,
                    limit, row.CategoryCode, row.MaterialCode, decimals, devices, [])));
            }
        }
        if (input.Kind == ProcurementDocumentKind.EquipmentAllocation && rows.Sum(r => r.Preview.Devices.Count) > 200)
            throw Invalid("Allocate at most 200 devices per document.");
        var department = await uow.Departments.FirstOrDefaultAsync(d => d.Code == departmentCode && d.Status == EntityStatus.Active, ct) ?? throw Invalid("Receiving department is unavailable.");
        var result = new DocumentScope(actor, department.Code, department.Name, department.Id, department.Id == await equipment.RequireConfiguredAsync(ct), rows);
        if (input.Kind == ProcurementDocumentKind.MaterialIssue) await SelectMaterialPositionsAsync(result, ct);
        return result;
    }

    private async Task SelectMaterialPositionsAsync(DocumentScope scope, CancellationToken ct)
    {
        var equipmentId = await equipment.RequireConfiguredAsync(ct);
        var warehouses = (await materialWarehouses.FindAsync(w => w.DepartmentId == equipmentId && w.Status == EntityStatus.Active, ct)).Select(w => w.Id).ToArray();
        var locations = await materialLocations.FindAsync(l => warehouses.Contains(l.WarehouseId) && l.Status == EntityStatus.Active, ct);
        var ids = locations.Select(l => l.Id).ToArray();
        var inventory = await materialBalances.FindAsync(b => ids.Contains(b.LocationId) && b.Quantity > 0, ct);
        var available = inventory.ToDictionary(b => (b.MaterialId, b.LocationId), b => b.Quantity);
        var selectedIds = scope.Rows.Select(r => r.Line.Id).ToArray();
        var reserved = await stockReservations.FindAsync(r => r.MaterialId != null && !selectedIds.Contains(r.RequestLineId), ct);
        foreach (var group in reserved.GroupBy(r => r.MaterialId!.Value))
        {
            var needed = group.Sum(r => r.Quantity - r.ConsumedQuantity);
            foreach (var balance in inventory.Where(b => b.MaterialId == group.Key).OrderBy(b => b.LocationId))
            { var key = (balance.MaterialId, balance.LocationId); var take = Math.Min(needed, available[key]); available[key] -= take; needed -= take; }
        }
        for (var index = 0; index < scope.Rows.Count; index++)
        {
            var row = scope.Rows[index]; var positions = new List<ProcurementStockPosition>(); var needed = row.Line.Quantity;
            var material = (await materialCatalog.FirstOrDefaultAsync(m => m.Code == row.Preview.MaterialCode, ct))!;
            foreach (var balance in inventory.Where(b => b.MaterialId == material.Id).OrderBy(b => b.LocationId))
            {
                var key = (balance.MaterialId, balance.LocationId); var take = Math.Min(needed, available[key]);
                if (take <= 0) continue;
                positions.Add(new(locations.Single(l => l.Id == balance.LocationId).Code, take)); available[key] -= take; needed -= take;
            }
            if (needed > 0) throw Conflict("MATERIAL_STOCK_RESERVED", "The selected lines exceed stock after commitments to other lines/tasks.");
            scope.Rows[index] = row with { Preview = row.Preview with { Positions = positions } };
        }
    }

    public Task<ProcurementCreatedDocument> CreateDocumentAsync(CreateProcurementDocument input, CancellationToken ct)
        => transaction.ExecuteAsync(async token => {
            Validate(input); var actor = await ReadActorAsync(token);
            if (input.RequestId == Guid.Empty) throw Invalid("A nonempty requestId is required.");
            var hash = CommandHash("SELECTED_DOCUMENT", input);
            var prior = await events.FirstOrDefaultAsync(e => e.CommandId == input.RequestId, token);
            if (prior is not null)
            {
                if (prior.Action != "DOCUMENT_SELECTION_CREATED" || prior.ActorAccountId != actor.Id || prior.PayloadHash != hash)
                    throw Conflict("IDEMPOTENCY_CONFLICT", "requestId already belongs to another command.");
                return ProcurementJson.Read<ProcurementCreatedDocument>(prior.Payload!);
            }
            var scope = await DocumentScopeAsync(input, token);
            if (string.IsNullOrWhiteSpace(input.Reason)) throw Invalid("A document reason is required.");
            var material = MaterialKind(input.Kind); var incoming = Incoming(input.Kind);
            foreach (var row in scope.Rows)
            {
                if (row.Input.Quantity <= 0 || row.Input.Quantity > row.Preview.QuantityLimit || (!incoming && row.Input.Quantity != row.Line.Quantity))
                    throw Invalid("The quantity exceeds the selected line's limit; allocations cover each selected line in full.");
                if (decimal.Round(row.Input.Quantity, row.Preview.DecimalPlaces) != row.Input.Quantity) throw Invalid("Quantity exceeds the unit precision.");
                foreach (var device in row.Input.Devices) { if (device is null) throw Invalid("Incoming devices cannot be null."); Validate(device); }
                if (input.Kind == ProcurementDocumentKind.EquipmentReceipt ? row.Input.Quantity != row.Input.Devices.Count : row.Input.Devices.Count != 0)
                    throw Invalid("Provide one new device per equipment receipt unit; other documents do not accept incoming devices.");
            }
            var bindings = scope.Rows.ToDictionary(r => (r.Request.DisplayCode, r.Line.SourceLineCode), _ => new List<RequestDeviceBinding>());
            ProcurementCreatedDocument result;
            if (input.Kind == ProcurementDocumentKind.EquipmentReceipt)
            {
                if (scope.Rows.Sum(r => r.Input.Quantity) > 200) throw Invalid("Receive at most 200 devices per batch.");
                var pending = scope.Rows.SelectMany(r => r.Input.Devices.Select(d => (Row: r, Device: d))).ToList();
                var receipt = await receiptCreation.CreateAsync(new CreateDeviceReceiptRequest { SupplierCode = input.SupplierCode ?? "",
                    RequestingDepartmentCode = scope.DepartmentCode, DeliveryDate = input.DeliveryDate ?? DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime),
                    DeliveryBatch = input.DeliveryBatch ?? "1", RequestCode = input.Reference, Notes = input.Notes,
                    Items = pending.Select(p => new DeviceReceiptItemRequest { CategoryCode = p.Row.Preview.CategoryCode, Name = p.Device.Name,
                        DeviceCode = p.Device.DeviceCode, SerialNumber = p.Device.SerialNumber }).ToList() }, token);
                foreach (var device in receipt.Items!)
                {
                    var index = pending.FindIndex(p => p.Row.Preview.CategoryCode == device.CategoryCode && TextNormalization.Name(p.Device.Name) == device.Name
                        && (string.IsNullOrWhiteSpace(p.Device.SerialNumber) ? null : p.Device.SerialNumber.Trim()) == device.SerialNumber
                        && (string.IsNullOrWhiteSpace(p.Device.DeviceCode) || BusinessCode.Normalize(p.Device.DeviceCode) == device.DeviceCode));
                    if (index < 0) throw Invalid("Incoming device could not be matched to its source line.");
                    var item = pending[index]; pending.RemoveAt(index);
                    bindings[(item.Row.Request.DisplayCode, item.Row.Line.SourceLineCode)].Add(new(item.Row.Line.SourceLineCode, device.DeviceCode, device.CategoryCode) { TaskCode = item.Row.Request.DisplayCode });
                }
                result = new("Receipt", receipt.ReceiptCode, "/receipts?code=" + Uri.EscapeDataString(receipt.ReceiptCode));
            }
            else if (!material)
            {
                foreach (var row in scope.Rows)
                    foreach (var option in row.Preview.Devices)
                    {
                        var device = (await uow.Devices.FirstOrDefaultAsync(d => d.DeviceCode == option.DeviceCode, token))!;
                        await workflow.PrepareStockAllocationAsync(row.Request.DisplayCode, row.Line.SourceLineCode, device, scope.DepartmentId, actor.Id, token);
                        bindings[(row.Request.DisplayCode, row.Line.SourceLineCode)].Add(new(row.Line.SourceLineCode, device.DeviceCode, row.Preview.CategoryCode) { TaskCode = row.Request.DisplayCode });
                    }
                var equipmentId = await equipment.RequireConfiguredAsync(token);
                var equipmentDepartment = (await uow.Departments.GetByIdAsync(equipmentId, token))!;
                if (scope.InternalUse)
                {
                    await internalDevices.PutSelectedIntoUseAsync(scope.Rows.SelectMany(r => r.Preview.Devices.Select(option => new PutDeviceIntoUseItem {
                        DeviceCode = option.DeviceCode, SourceLineCode = r.Line.SourceLineCode, ResponsibleAccountCode = input.ResponsibleAccountCode ?? "", Notes = input.Reason })).ToArray(), token);
                    result = new("InternalUse", CSVC.UseCases.Common.FeatureCode.New("SD"), "/devices");
                }
                else
                {
                    var transfer = await purchaseDelivery.CreateSelectedAsync(new CreateDeviceTransferRequest { SourceDepartmentCode = equipmentDepartment.Code,
                        TargetDepartmentCode = scope.DepartmentCode, TargetResponsibleAccountCode = input.ResponsibleAccountCode ?? "", Reason = input.Reason, Notes = input.Notes,
                        Items = scope.Rows.SelectMany(r => r.Preview.Devices).Select(d => new DeviceTransferDeviceRequest { DeviceCode = d.DeviceCode }).ToList() }, token);
                    result = new("Allocation", transfer.TransferCode, "/transfers?code=" + Uri.EscapeDataString(transfer.TransferCode));
                }
            }
            else
            {
                var materialInputs = scope.Rows.SelectMany(r => incoming
                    ? new[] { (Row: r, Input: new MaterialLineInput { MaterialCode = r.Preview.MaterialCode!, Quantity = r.Input.Quantity, LocationCode = r.Input.LocationCode }) }
                    : r.Preview.Positions.Select(p => (Row: r, Input: new MaterialLineInput { MaterialCode = r.Preview.MaterialCode!, Quantity = p.Quantity, LocationCode = p.LocationCode }))).ToList();
                var doc = await materialDocuments.CreateDocumentAsync(new CreateMaterialDocument { RequestId = input.RequestId,
                    Kind = incoming ? MaterialDocumentKind.Receipt : MaterialDocumentKind.Issue, Reason = input.Reason, Notes = input.Notes, Reference = input.Reference,
                    SupplierCode = input.SupplierCode, TargetDepartmentCode = scope.DepartmentCode, Lines = materialInputs.Select(p => p.Input).ToList() }, token);
                var record = (await materialRecords.FirstOrDefaultTrackedAsync(d => d.Code == doc.Summary.Code, token))!;
                record.ProcurementRequestId = scope.Rows[0].Request.Id;
                foreach (var line in record.Lines)
                {
                    var source = materialInputs[line.LineNo - 1].Row;
                    line.SourceLineCode = source.Line.SourceLineCode; line.ProcurementRequestLineId = source.Line.Id;
                }
                result = new(incoming ? "MaterialReceipt" : "MaterialIssue", record.Code, "/materials?code=" + Uri.EscapeDataString(record.Code));
            }
            var kind = Enum.Parse<RequestDocumentKind>(result.Kind);
            var anchor = true;
            foreach (var group in scope.Rows.GroupBy(r => r.Request.Id))
            {
                var request = group.First().Request;
                var scopedBindings = group.SelectMany(r => material ? (IEnumerable<RequestDeviceBinding>)new[] { new RequestDeviceBinding(r.Line.SourceLineCode, "") { TaskCode = request.DisplayCode } }
                    : bindings[(request.DisplayCode, r.Line.SourceLineCode)]).ToArray();
                await documentLinks.AddAsync(new ProcurementDocumentLink { RequestId = request.Id, Kind = kind, DocumentCode = result.DocumentCode,
                    BindingsJson = ProcurementJson.Write(scopedBindings), LinkedByAccountId = actor.Id, LinkedAt = clock.GetUtcNow() }, token);
                request.Version++;
                await events.AddAsync(new ProcurementRequestEvent { RequestId = request.Id, CommandId = anchor ? input.RequestId : null, ActorAccountId = actor.Id,
                    PayloadHash = anchor ? hash : null, Action = "DOCUMENT_SELECTION_CREATED", Outcome = result.Kind, Reason = result.DocumentCode,
                    Payload = ProcurementJson.Write(new { result.Kind, result.DocumentCode, result.Path,
                        lines = group.Select(r => new { taskCode = request.DisplayCode, r.Line.SourceLineCode, r.Input.Quantity }) }), OccurredAt = clock.GetUtcNow() }, token);
                anchor = false;
            }
            foreach (var request in scope.Rows.Select(r => r.Request).DistinctBy(r => r.Id)) await workflow.RefreshPurchaseAsync(request.Id, actor.Id, token);
            return result;
        }, ct);
}

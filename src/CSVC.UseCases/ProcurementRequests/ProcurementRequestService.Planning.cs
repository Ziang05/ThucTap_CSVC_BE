using CSVC.UseCases.Devices;
using CSVC.Core.Accounts;
using CSVC.Core.Common;
using CSVC.Core.Devices;
using CSVC.Core.Materials;
using CSVC.Core.ProcurementRequests;
using CSVC.UseCases.Common;

namespace CSVC.UseCases.ProcurementRequests;

public sealed partial class ProcurementRequestService
{
    public Task SaveStockFulfillmentAsync(string code, SaveStockFulfillment input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ReadActorAsync(token); Validate(input);
            var request = await requests.GetAsync(code, true, token) ?? throw Missing();
            RequireVisible(request, actor);
            var hash = CommandHash(request.DisplayCode, input);
            if (await ReplayCommandAsync(request, input.RequestId, actor.Id, hash, token)) return true;
            await EditableAsync(code, input.Version, token);
            await assignment.RequireAsync(code, actor.Id, token);
            RequireStockPurchase(request);
            if (request.RequiresReview || request.MappingIssue is not null)
                throw Conflict("SOURCE_REQUEST_NOT_READY", "Resolve source changes before saving stock fulfillment.");
            var documents = await workflow.DocumentsAsync(request, token);
            if (documents.Any(d => d.Open || (d.Executed && d.Kind is not (RequestDocumentKind.Receipt or RequestDocumentKind.MaterialReceipt))))
                throw Conflict("SOURCE_FULFILLMENT_IN_USE", "Finish or cancel pending documents before changing the stock plan; delivered stock cannot be reselected.");
            var scope = request.Lines.Where(l => l.Kind is ProcurementLineKind.Equipment or ProcurementLineKind.Material).ToArray();
            if (input.Lines.Any(l => l is null)) throw Invalid("Stock plan lines cannot be null.");
            foreach (var plan in input.Lines) Validate(plan);
            var codes = input.Lines.Select(l => BusinessCode.Normalize(l.SourceLineCode)).ToArray();
            if (codes.Length != scope.Length || codes.Distinct().Count() != codes.Length || scope.Any(l => !codes.Contains(l.SourceLineCode)))
                throw Invalid("Provide every equipment/material line exactly once, including zero stock fulfillment.");
            var catalogs = await workflow.LinesAsync(request, token);
            if (catalogs.Any(l => l.Kind != ProcurementLineKind.Service && l.CatalogMissing))
                throw Conflict("SOURCE_CATALOG_REQUIRED", "All source catalogs must be synchronized before selecting stock.");
            var receivedCodes = documents.Where(d => d.Kind == RequestDocumentKind.Receipt && d.Status == "Completed")
                .SelectMany(d => d.Bindings).Select(b => b.DeviceCode).ToHashSet();
            var allDeviceCodes = input.Lines.SelectMany(l => l.DeviceCodes).Select(BusinessCode.Normalize).ToArray();
            if (allDeviceCodes.Any(c => c is null) || allDeviceCodes.Distinct().Count() != allDeviceCodes.Length)
                throw Invalid("A device can satisfy only one source line.");
            var devices = await uow.Devices.FindAsync(d => allDeviceCodes.Contains(d.DeviceCode), token);
            if (devices.Count != allDeviceCodes.Length) throw Invalid("A selected stock device does not exist.");
            await transaction.LockDevicesAsync(devices.Select(d => d.Id), token);
            var departmentId = await equipment.RequireConfiguredAsync(token);
            var next = new List<ProcurementStockReservation>();
            var materialCheck = new MaterialDocument { Code = "PLAN", CreateHash = "PLAN", Reason = "Stock fulfillment", Kind = MaterialDocumentKind.Issue,
                DepartmentId = departmentId, ProcurementRequestId = request.Id };
            foreach (var plan in input.Lines)
            {
                var line = scope.Single(l => l.SourceLineCode == BusinessCode.Normalize(plan.SourceLineCode));
                var catalog = catalogs.Single(l => l.SourceLineCode == line.SourceLineCode);
                var received = line.Kind == ProcurementLineKind.Equipment
                    ? documents.Where(d => d.Kind == RequestDocumentKind.Receipt && d.Status == "Completed").SelectMany(d => d.Bindings).Count(b => b.SourceLineCode == line.SourceLineCode)
                    : documents.Where(d => d.Kind == RequestDocumentKind.MaterialReceipt && d.Status == "Completed").SelectMany(d => d.MaterialBindings ?? []).Where(b => b.SourceLineCode == line.SourceLineCode).Sum(b => b.Quantity);
                if (plan.Quantity + received > line.Quantity) throw Invalid("Stock fulfillment plus completed incoming goods cannot exceed the requested quantity.");
                if (line.Kind == ProcurementLineKind.Equipment)
                {
                    if (plan.Quantity != plan.DeviceCodes.Count) throw Invalid("Equipment fulfillment quantity must equal the number of selected devices.");
                    foreach (var deviceCode in plan.DeviceCodes.Select(BusinessCode.Normalize))
                    {
                        var device = devices.Single(d => d.DeviceCode == deviceCode);
                        DeviceLifecycle.RequireNotDisposed(device.DisposedAt);
                        var category = await uow.DeviceCategories.GetByIdAsync(device.CategoryId, token);
                        if (receivedCodes.Contains(device.DeviceCode) || device.DepartmentId != departmentId || device.Quantity != 1
                            || device.UseState != DeviceUseState.InStorage || device.Condition != DeviceCondition.Good
                            || category is null || category.DisplayCode != catalog.CategoryCode || category.Status != EntityStatus.Active)
                            throw Invalid("Select usable existing stock of the matching category in QTTB; newly received task devices cannot also count as stock fulfillment.");
                        var owned = await uow.DeviceOperationHolds.IsOwnedByAsync(device.DeviceCode, DeviceOperationKind.Procurement, request.Id, token);
                        if ((!owned && await uow.DeviceOperationHolds.ExistsForDeviceAsync(device.Id, token))
                            || await serviceHolds.ExistsAsync(h => h.DeviceId == device.Id, token))
                            throw Conflict("DEVICE_BUSY", "A selected device is reserved by another operation.");
                        next.Add(new() { RequestId = request.Id, RequestLineId = line.Id, DeviceId = device.Id, Quantity = 1 });
                    }
                }
                else
                {
                    if (plan.DeviceCodes.Count != 0) throw Invalid("Material fulfillment accepts a quantity, not device codes.");
                    var material = (await materialCatalog.FirstOrDefaultAsync(m => m.Code == catalog.MaterialCode, token))!;
                    var unit = (await materialUnits.GetByIdAsync(material.UnitId, token))!;
                    if (decimal.Round(plan.Quantity, unit.DecimalPlaces) != plan.Quantity) throw Invalid("Material quantity exceeds the unit's decimal precision.");
                    if (plan.Quantity > 0)
                    {
                        next.Add(new() { RequestId = request.Id, RequestLineId = line.Id, MaterialId = material.Id, Quantity = plan.Quantity });
                        materialCheck.Lines.Add(new() { MaterialId = material.Id, Quantity = plan.Quantity, ProcurementRequestLineId = line.Id,
                            MaterialCodeSnapshot = material.Code, MaterialNameSnapshot = material.Name, UnitCodeSnapshot = unit.Code, UnitNameSnapshot = unit.Name });
                    }
                }
                line.StockFulfillmentQuantity = plan.Quantity;
            }
            await workflow.RequireMaterialReservationsAsync(materialCheck, token, replacingPlanForTask: request.Id);
            await workflow.ReleaseStockReservationsAsync(request, token);
            // Flush deletes before adding replacement rows with the same unique keys, inside the outer transaction.
            await uow.CommitAsync(token);
            await stockReservations.AddRangeAsync(next, token);
            foreach (var reservation in next.Where(r => r.DeviceId is not null))
            {
                var device = devices.Single(d => d.Id == reservation.DeviceId);
                if (!await uow.DeviceOperationHolds.TryAcquireAsync(new DeviceOperationHold { DeviceCode = device.DeviceCode,
                    DeviceId = device.Id, OperationKind = DeviceOperationKind.Procurement, OperationId = request.Id, HeldAt = clock.GetUtcNow() }, token))
                    throw Conflict("DEVICE_BUSY", "A selected device is reserved by another operation.");
            }
            request.StockPlanConfirmedAt = clock.GetUtcNow(); request.Version++;
            await CommandEventAsync(request, input.RequestId, actor.Id, hash, "STOCK_FULFILLMENT_SAVED", "Saved", input.Lines, token);
            await workflow.RefreshPurchaseAsync(request.Id, actor.Id, token);
            return true;
        }, ct);

    public async Task<PagedResult<ProcurementDeviceOption>> StockDevicesAsync(string code, string sourceLineCode, ProcurementDeviceQuery query, CancellationToken ct)
    {
        var actor = await ReadActorAsync(ct); Validate(query);
        if (actor.Role == RoleCodes.DepartmentStaff) throw ForbiddenSource();
        var request = await requests.GetAsync(code, false, ct) ?? throw Missing(); RequireVisible(request, actor); RequireStockPurchase(request);
        var line = (await workflow.LinesAsync(request, ct)).SingleOrDefault(l => l.SourceLineCode == BusinessCode.Normalize(sourceLineCode) && l.Kind == ProcurementLineKind.Equipment)
            ?? throw Invalid("Select an equipment source line.");
        if (line.CatalogMissing || line.CategoryCode is null) throw Conflict("SOURCE_CATALOG_REQUIRED", "Synchronize the source category first.");
        var reservations = await stockReservations.FindAsync(r => r.RequestId == request.Id && r.DeviceId != null, ct);
        var selectedIds = reservations.Where(r => r.RequestLineId == request.Lines.Single(l => l.SourceLineCode == line.SourceLineCode).Id).Select(r => r.DeviceId).ToArray();
        var selected = (await uow.Devices.FindAsync(d => selectedIds.Contains(d.Id), ct)).Select(d => d.DeviceCode).ToArray();
        var received = (await workflow.DocumentsAsync(request, ct)).Where(d => d.Kind == RequestDocumentKind.Receipt && d.Status == "Completed")
            .SelectMany(d => d.Bindings).Select(b => b.DeviceCode).ToArray();
        var page = await uow.Devices.ProcurementOptionsAsync(await equipment.RequireConfiguredAsync(ct), request.Id, selected, received, line.CategoryCode, query, ct);
        return page;
    }

    public async Task<PagedResult<ProcurementTaskLineDto>> TaskLinesAsync(ProcurementTaskLineQuery query, CancellationToken ct)
    {
        var actor = await ReadActorAsync(ct); Validate(query);
        if (actor.Role == RoleCodes.DepartmentStaff) throw ForbiddenSource();
        if ((query.AssignedToMe || query.Assigned) && query.Unassigned) throw Invalid("Choose one responsibility filter.");
        if (query.LineKind == ProcurementLineKind.Service || query.RequestType == ProcurementRequestType.Repair) throw Invalid("Task lines contain purchase equipment and materials only.");
        var page = await requests.TaskLineKeysAsync(query, ct, actor.Role == RoleCodes.DepartmentStaff ? actor.DepartmentCode : null,
            actor.Role == RoleCodes.EquipmentStaff || query.AssignedToMe ? actor.Id : null);
        var result = new List<ProcurementTaskLineDto>();
        foreach (var group in page.Items.GroupBy(k => k.TaskCode))
        {
            var request = (await requests.GetAsync(group.Key, false, ct))!;
            var detail = await GetAsync(group.Key, ct);
            var stock = await workflow.StockAsync(request, ct);
            var department = await uow.Departments.FirstOrDefaultAsync(d => d.Code == request.RequestingDepartmentCode, ct);
            foreach (var key in group)
            {
                var line = detail.Lines.Single(l => l.SourceLineCode == key.SourceLineCode);
                var row = (line.Kind == ProcurementLineKind.Material ? stock.MaterialLines : stock.Lines).Single(l => l.SourceLineCode == key.SourceLineCode);
                result.Add(new(detail.Summary with { AssigneeAccountCode = detail.Assignment?.AccountCode, AssigneeName = detail.Assignment?.FullName },
                    request.ParentRequest?.Title, department?.Name ?? request.RequestingDepartmentCode, line, row));
            }
        }
        return new(result, page.TotalCount, page.Page, page.PageSize);
    }

    public async Task<IReadOnlyList<ProcurementReceivedDevice>> ReceivedDevicesAsync(string code, CancellationToken ct)
    {
        var actor = await ReadActorAsync(ct);
        var request = await requests.GetAsync(code, false, ct) ?? throw Missing(); RequireVisible(request, actor); RequireStockPurchase(request);
        var documents = await workflow.DocumentsAsync(request, ct);
        var result = new List<ProcurementReceivedDevice>();
        foreach (var receipt in documents.Where(d => d.Kind == RequestDocumentKind.Receipt && d.Status == "Completed"))
        {
            var record = (await uow.DeviceReceipts.FirstOrDefaultAsync(r => r.ReceiptCode == receipt.DocumentCode, ct))!;
            foreach (var binding in receipt.Bindings)
            {
                var device = (await uow.Devices.FirstOrDefaultAsync(d => d.DeviceCode == binding.DeviceCode, ct))!;
                var allocation = documents.FirstOrDefault(d => d.Kind is RequestDocumentKind.Allocation or RequestDocumentKind.InternalUse
                    && (d.Executed || d.Open) && d.Bindings.Any(b => b.SourceLineCode == binding.SourceLineCode && b.DeviceCode == binding.DeviceCode));
                result.Add(new(binding.SourceLineCode, device.DeviceCode, device.Name, device.SerialNumber, receipt.DocumentCode,
                    $"/receipts?code={Uri.EscapeDataString(receipt.DocumentCode)}", record.CompletedAt,
                    allocation is null ? "NotAllocated" : allocation.Status == "Completed" ? "Received" : "AwaitingReceipt"));
            }
        }
        return result.OrderByDescending(r => r.ReceivedAt).ThenBy(r => r.DeviceCode).ToArray();
    }
}

using CSVC.UseCases.Devices;
using CSVC.UseCases.ProcurementRequests;
using CSVC.Core.ProcurementRequests;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSVC.Core.Accounts;
using CSVC.Core.Common;
using CSVC.Core.DamageReports;
using CSVC.UseCases.DamageReports;
using CSVC.Core.Devices;
using CSVC.Core.RepairRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Abstractions.Security;
using CSVC.UseCases.Common;
using CSVC.UseCases.Exceptions;
using CSVC.UseCases.ServiceOrders.DTOs;

namespace CSVC.UseCases.ServiceOrders;

public sealed partial class ServiceOrderService(
    IServiceOrderRepository orders, IRepository<ServiceOrderHistory> history, IRepository<ExportHistory> exportHistory,
    IUnitOfWork unitOfWork, IInventoryTransaction transaction, ICurrentAccount current, TimeProvider clock,
    IRepository<ServiceOrderDeviceHold> holds, IRepository<ExportDeviceGuard> guards,
    IRepository<ExportSlipItem> exportItems, IRepository<ExportReturnSlip> returns,
    IRepository<ExportReturnSlipItem> returnItems, IRepository<ExportReturnHistory> returnHistory,
    CSVC.UseCases.Settings.IEquipmentDepartmentPolicy equipment, IRepository<CSVC.Core.DamageReports.DamageReport> damageReports, IBusinessCodeGenerator codeGenerator, IProcurementWorkflow procurement, CSVC.UseCases.Materials.IMaterialWorkflow materialWorkflow,
    IRequestAssignmentPolicy assignment, Maintenance.MaintenanceScheduleService maintenance,
    IDamageSessionRepository damageSessions, IRepository<DeviceDamageSession> damageSessionsForRepair, IRepository<DamageReportDecision> damageDecisions,
    IRepository<RepairRequestAttempt> repairAttempts) : IServiceOrderService
{
    public async Task<PagedResult<ServiceOrderDto>> ListAsync(ServiceOrderListQuery query, CancellationToken ct)
    {
        var actor = await RequireActorAsync(null, ct);
        Validate(query);
        if (query.CreatedFrom > query.CreatedTo) throw Validation("The creation date range is invalid.");
        var repairViewer = await GetRepairViewerAsync(actor, ct);
        var page = await orders.ListAsync(query, actor, repairViewer, ct);
        var codes = await AccountCodesAsync(page.Items, ct);
        return new(page.Items.Select(x => ToDto(x, codes, repairViewer: repairViewer)).ToArray(), page.TotalCount, page.Page, page.PageSize);
    }

    public async Task<ServiceOrderDto> GetAsync(string code, CancellationToken ct)
    {
        var actor = await RequireActorAsync(null, ct);
        var repairViewer = await GetRepairViewerAsync(actor, ct);
        var order = await LoadAsync(code, false, ct);
        RequireDocumentRead(VisibleItems(order, repairViewer));
        var heldDeviceIds = order.Status is ServiceWorkflowStatus.Created or ServiceWorkflowStatus.PendingApproval
            ? await orders.FindHeldDeviceIdsAsync(order.Id, ct)
            : null;
        return ToDto(order, await AccountCodesAsync([order], ct), heldDeviceIds, repairViewer);
    }

    public Task<ServiceOrderDto> CreateAsync(CreateServiceOrderRequest request, CancellationToken ct)
        => CreateCoreAsync(request, null, ct);

    public Task<ServiceOrderDto> StartSourceExecutionAsync(CreateServiceOrderRequest request, Guid sourceRequestId, CancellationToken ct)
        => CreateCoreAsync(request, sourceRequestId, ct);

    public Task<ServiceOrderDto> StartAssignedRepairAsync(CreateServiceOrderRequest request, Guid assignedById, CancellationToken ct)
        => CreateCoreAsync(request, null, ct, assignedById);

    public Task<ServiceOrderDto> CreateAssignedRepairDraftAsync(CreateServiceOrderRequest request, Guid assignedById, CancellationToken ct)
        => CreateCoreAsync(request, null, ct, assignedById, saveAssignedDraft: true);

    private Task<ServiceOrderDto> CreateCoreAsync(CreateServiceOrderRequest request, Guid? sourceRequestId, CancellationToken ct,
        Guid? assignedById = null, bool saveAssignedDraft = false)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(null, token);
            ValidateCreate(request);
            var hash = Fingerprint(request);
            var existing = await orders.GetByCreateRequestAsync(request.RequestId, token);
            if (existing is not null)
            {
                if (existing.CreatedByAccountId != actor || existing.CreateRequestHash != hash || existing.SourceRequestId != sourceRequestId) throw IdempotencyConflict();
                if (assignedById is null && existing.RepairRequestAttempts.Count > 0) throw IdempotencyConflict();
                var repairViewer = await GetRepairViewerAsync(actor, token);
                RequireDocumentRead(VisibleItems(existing, repairViewer));
                return ToDto(existing, await AccountCodesAsync([existing], token), repairViewer: repairViewer);
            }
            if (request.OrderType == ServiceOrderType.Repair && sourceRequestId is null && Clean(request.SourceRequestCode) is not null)
                throw Conflict("REPAIR_SOURCE_REQUIRED", "Start repairs with a PMMS source through its assigned request.");
            if (sourceRequestId is null && request.Items.Any(item => Clean(item.SourceLineCode) is not null))
                throw Validation("Source line codes require a source request.");
            var now = clock.GetUtcNow();
            var codeKind = request.OrderType == ServiceOrderType.Maintenance ? BusinessCodeKind.MaintenanceOrder : BusinessCodeKind.RepairOrder;
            var order = new ServiceOrder
            {
                DisplayCode = await codeGenerator.NextAsync(codeKind, token),
                OrderType = request.OrderType, CreateRequestId = request.RequestId, CreateRequestHash = hash,
                CreatedByAccountId = actor, CreatedAt = now, Notes = Clean(request.Notes), SpecializedHandlingReason = Clean(request.SpecializedHandlingReason),
                Status = sourceRequestId is null ? ServiceWorkflowStatus.Created : ServiceWorkflowStatus.PendingApproval,
                IsPrivate = sourceRequestId is null,
                SourceRequestId = sourceRequestId, SourceRequestCode = sourceRequestId is null ? null : request.SourceRequestCode,
                ExecutionStartedByAccountId = sourceRequestId is null ? null : actor, ExecutionStartedAt = sourceRequestId is null ? null : now
            };
            if (assignedById is not null)
            {
                if (order.OrderType != ServiceOrderType.Repair || sourceRequestId is not null) throw Validation("Select an assigned repair.");
                if (!saveAssignedDraft)
                    AuthorizeAssignedRepair(order, assignedById.Value, request.RequestId, now);
            }
            var devices = await PopulateItemsAsync(order, request.Items, sourceRequestId is null, token, assignedById.HasValue);
            await orders.AddAsync(order, token);
            if (request.SourceRequestCode is not null && order.OrderType != ServiceOrderType.Repair) throw Validation("Use a Repair order for the source repair or upgrade request.");
            await AuditAsync(order, request.RequestId, actor, "SERVICE_CREATED", null, null, null, token);
            if (sourceRequestId is not null)
            {
                if (request.OrderType != ServiceOrderType.Repair) throw Validation("Source handling applies to Repair requests.");
                var sourceBindings = new List<RequestDeviceBinding>();
                foreach (var input in request.Items)
                {
                    var device = devices.Single(d => d.DeviceCode == Code(input.DeviceCode));
                    sourceBindings.Add(new(input.SourceLineCode ?? "", device.DeviceCode,
                        (await unitOfWork.DeviceCategories.GetByIdAsync(device.CategoryId, token))!.DisplayCode,
                        input.ExecutionMethod.ToString(), Clean(input.DamageReportCode) is null ? null : Code(input.DamageReportCode))
                        { SpecializedHandlingReason = order.SpecializedHandlingReason });
                }
                await procurement.AttachAsync(request.SourceRequestCode, RequestDocumentKind.Repair, order.DisplayCode, Guid.Empty,
                    sourceBindings, actor, token);
            }
            if (sourceRequestId is not null || assignedById is not null && !saveAssignedDraft)
                await BeginExecutionAsync(order, request.RequestId, actor, assignedById ?? actor, now, token);
            return ToDto(order, await AccountCodesAsync([order], token));
        }, ct);

    private static void AuthorizeAssignedRepair(ServiceOrder order, Guid assignedById, Guid requestId, DateTimeOffset now)
    {
        order.IsPrivate = false;
        // The approval fields satisfy the service/export integrity constraints. The audit event names the actor who starts the work.
        order.ApprovedByAccountId = assignedById;
        order.ApprovedAt = now;
        order.ApprovalRequestId = requestId;
    }

    private async Task BeginExecutionAsync(ServiceOrder order, Guid requestId, Guid actor, Guid heldById,
        DateTimeOffset now, CancellationToken ct, ServiceWorkflowStatus? previousStatus = null)
    {
        previousStatus ??= order.Status;
        foreach (var item in order.Items)
        {
            if (await guards.ExistsAsync(g => g.DeviceId == item.DeviceId, ct)) throw Busy();
            await holds.AddAsync(new ServiceOrderDeviceHold { DeviceId = item.DeviceId, ServiceOrderId = order.Id,
                ServiceOrderItemId = item.Id, HeldByAccountId = heldById, HeldAt = now }, ct);
            item.ExecutionStatus = ServiceItemStatus.InProgress; item.Version++;
            await AuditAsync(order, requestId, actor, "HOLD_ACQUIRED", null, item, null, ct);
        }
        order.Status = ServiceWorkflowStatus.InProgress;
        order.Version++;
        var action = order.SourceRequestId.HasValue ? "SOURCE_EXECUTION_STARTED" : "ASSIGNED_REPAIR_STARTED";
        await AuditAsync(order, requestId, actor, action, previousStatus, null, null, ct);
    }

    private async Task<IReadOnlyList<Device>> PopulateItemsAsync(ServiceOrder order, IReadOnlyList<ServiceItemRequest> inputs,
        bool linkOpenByDefault, CancellationToken ct, bool fromAssignedTask = false)
    {
        var deviceCodes = inputs.Select(x => Code(x.DeviceCode)).ToArray();
        var devices = await unitOfWork.Devices.FindAsync(x => deviceCodes.Contains(x.DeviceCode), ct);
        if (devices.Count != deviceCodes.Length) throw Missing("DEVICE_NOT_FOUND");
        await transaction.LockDevicesAsync(devices.Select(x => x.Id), ct);
        foreach (var (input, index) in inputs.Select((x, i) => (x, i)))
        {
            var device = devices.Single(x => x.DeviceCode == Code(input.DeviceCode));
            await ValidateDeviceAsync(device, order.OrderType, ct);
            var item = new ServiceOrderItem
            {
                ServiceOrderId = order.Id, ItemNo = index + 1, DeviceId = device.Id,
                ExecutionMethod = input.ExecutionMethod, WorkDescription = Clean(input.WorkDescription), Notes = Clean(input.Notes),
                DeviceCodeSnapshot = device.DeviceCode, DeviceNameSnapshot = device.Name, SerialSnapshot = device.SerialNumber
            };
            if (order.OrderType == ServiceOrderType.Maintenance)
            {
                item.MaintenancePeriod = await maintenance.ResolveOrderPeriodLockedAsync(device, input.MaintenancePeriodId, ct);
                item.MaintenancePeriodId = item.MaintenancePeriod?.Id;
            }
            if (Clean(input.DamageReportCode) is { } reportCode)
            {
                if (order.OrderType != ServiceOrderType.Repair) throw Validation("Only Repair items may reference a damage report.");
                var report = await damageReports.FirstOrDefaultTrackedAsync(r => r.ReportCode == Code(reportCode) && r.DeviceId == device.Id, ct)
                    ?? throw Validation("Damage report must exist and concern this device.");
                item.RepairDetail = new() { ServiceOrderItemId = item.Id, DamageReportId = report.Id, DamageReport = report };
            }
            else if (order.OrderType == ServiceOrderType.Repair) item.RepairDetail = new() { ServiceOrderItemId = item.Id };
            if (order.OrderType == ServiceOrderType.Repair)
            {
                item.DamageSessionId = await ResolveDamageSessionLockedAsync(device.Id, item.RepairDetail?.DamageReportId,
                    input, linkOpenByDefault, ct);
                if (!fromAssignedTask && item.DamageSessionId is { } sessionId)
                    await RequireUnassignedRepairSessionAsync(sessionId, ct);
            }
            order.Items.Add(item);
        }
        return devices;
    }

    public Task ApproveAsync(string code, ServiceTransitionRequest request, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(RoleCodes.EquipmentManager, token);
            Validate(request); RequireRequest(request.RequestId);
            var order = await LoadAsync(code, true, token, review: true);
            if (order.ApprovalRequestId == request.RequestId)
            {
                if (order.ApprovedByAccountId != actor) throw IdempotencyConflict();
                return true;
            }
            RequireVersion(order.Version, request.Version);
            RequireStatus(order.Status, ServiceWorkflowStatus.PendingApproval);
            await transaction.LockDevicesAsync(order.Items.Select(x => x.DeviceId), token);
            foreach (var item in order.Items.Where(item => item.MaintenancePeriodId.HasValue))
            {
                var device = await unitOfWork.Devices.GetByIdAsync(item.DeviceId, token) ?? throw Missing("DEVICE_NOT_FOUND");
                await maintenance.AdvanceLockedAsync(device, token);
                await maintenance.RequireDueLockedAsync(item.MaintenancePeriodId!.Value, device, false, token);
            }
            var now = clock.GetUtcNow();
            foreach (var item in order.Items)
            {
                var device = await unitOfWork.Devices.GetByIdAsync(item.DeviceId, token) ?? throw Missing("DEVICE_NOT_FOUND");
                await ValidateDeviceAsync(device, order.OrderType, token);
                if (item.DamageSessionId is { } sessionId)
                {
                    await RequireOpenDamageSessionAsync(device.Id, sessionId, token);
                    await RequireUnassignedRepairSessionAsync(sessionId, token);
                }
                if (await guards.ExistsAsync(x => x.DeviceId == device.Id, token)) throw Busy();
                await holds.AddAsync(new ServiceOrderDeviceHold { DeviceId = device.Id, ServiceOrderId = order.Id,
                    ServiceOrderItemId = item.Id, HeldByAccountId = actor, HeldAt = now }, token);
                item.ExecutionStatus = ServiceItemStatus.InProgress;
                item.Version++;
                await AuditAsync(order, request.RequestId, actor, "HOLD_ACQUIRED", null, item, null, token);
            }
            order.Status = ServiceWorkflowStatus.InProgress; order.ApprovedByAccountId = actor;
            order.ApprovedAt = now; order.ApprovalRequestId = request.RequestId; order.Version++;
            await AuditAsync(order, request.RequestId, actor, "SERVICE_APPROVED", ServiceWorkflowStatus.PendingApproval, null, null, token);
            return true;
        }, ct);

    public Task CancelAsync(string code, CancelServiceOrderRequest request, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(null, token);
            Validate(request); RequireRequest(request.RequestId);
            var reason = Clean(request.Reason) ?? throw Validation("A cancel reason is required.");
            var order = await LoadAsync(code, true, token);
            if (order.RepairRequestAttempts.Count == 0 && order.CreatedByAccountId != actor && !await assignment.RequireDocumentAsync(CSVC.Core.ProcurementRequests.RequestDocumentKind.Repair, order.DisplayCode, actor, token)) throw Forbidden();
            if (order.CancelRequestId == request.RequestId)
            {
                if (order.CanceledByAccountId != actor || order.CancelReason != reason) throw IdempotencyConflict();
                return true;
            }
            RequireVersion(order.Version, request.Version);
            var previousStatus = order.Status;
            if (previousStatus != ServiceWorkflowStatus.Created)
                RequireStatus(previousStatus, ServiceWorkflowStatus.PendingApproval);
            await transaction.LockDevicesAsync(order.Items.Where(item => item.MaintenancePeriodId.HasValue).Select(item => item.DeviceId), token);
            order.Status = ServiceWorkflowStatus.Canceled; order.CanceledByAccountId = actor;
            order.CanceledAt = clock.GetUtcNow(); order.CancelRequestId = request.RequestId; order.CancelReason = reason; order.Version++;
            await AuditAsync(order, request.RequestId, actor, "SERVICE_CANCELED", previousStatus, null, null, token);
            return true;
        }, ct);

    public Task RecordResultsAsync(string code, RecordServiceResultsRequest request, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(null, token);
            Validate(request); RequireRequest(request.RequestId);
            if (request.Items is null || request.Items.Count is < 1 or > 100) throw Validation("Supply 1 to 100 results.");
            foreach (var input in request.Items)
            {
                if (input is null) throw Validation("Result items cannot be null.");
                Validate(input);
                if (input.Result is not (ServiceItemStatus.Completed or ServiceItemStatus.Failed or ServiceItemStatus.NotExecuted))
                    throw Validation("A professional result must be Completed, Failed or NotExecuted.");
                if (Clean(input.Description) is null) throw Validation("A result description is required.");
            }
            if (request.Items.Select(x => x.ItemNo).Distinct().Count() != request.Items.Count) throw Validation("Duplicate result item numbers.");
            var order = await LoadAsync(code, true, token, itemAction: true);
            RequireAssignedRepairItems(order, SelectItems(order, request.Items.Select(x => x.ItemNo)));
            var prior = order.Items.Where(x => x.ResultRequestId == request.RequestId).ToArray();
            if (prior.Length > 0)
            {
                if (prior.Length != request.Items.Count || request.Items.Any(input => !prior.Any(x => x.ItemNo == input.ItemNo
                    && x.ExecutionStatus == input.Result && x.ResultDescription == Clean(input.Description)
                    && (x.MaintenancePeriodId.HasValue && input.Result == ServiceItemStatus.Completed || x.PerformedOn == input.PerformedOn)
                    && x.ResultRecordedByAccountId == actor)))
                    throw IdempotencyConflict();
                return true;
            }
            // Older clients send only the order version. New clients can submit results for independent items.
            if (request.Items.Any(input => !input.Version.HasValue))
                RequireVersion(order.Version, request.Version);
            var selected = request.Items.Select(input =>
            {
                var item = order.Items.SingleOrDefault(x => x.ItemNo == input.ItemNo)
                    ?? throw Validation("The result item does not belong to this order.");
                RequireVersion(item.Version, input.Version);
                return item;
            }).ToArray();
            RequireStatus(order.Status, ServiceWorkflowStatus.InProgress);
            await transaction.LockDevicesAsync(selected.Select(x => x.DeviceId), token);
            foreach (var item in selected.Where(item => item.MaintenancePeriodId.HasValue))
            {
                var device = await unitOfWork.Devices.GetByIdAsync(item.DeviceId, token) ?? throw Missing("DEVICE_NOT_FOUND");
                await maintenance.AdvanceLockedAsync(device, token);
            }
            await materialWorkflow.RequireServiceReconciledAsync(order, selected.Select(x => x.DeviceId).ToArray(), token);
            var recordedAt = clock.GetUtcNow();
            foreach (var item in selected)
            {
                if (item.ExecutionStatus != ServiceItemStatus.InProgress) throw InvalidTransition();
                var guard = await guards.FirstOrDefaultAsync(g => g.DeviceId == item.DeviceId, token);
                if (guard?.GuardState == ExportGuardState.HeldForExport)
                    throw Conflict("EXPORT_RESULT_PENDING", "Record the pending export result before the professional outcome.");
                if (guard?.GuardState == ExportGuardState.AwaitingReturn)
                    throw Conflict("EXPORT_RETURN_PENDING", "Record return of the device before recording a maintenance or repair result.");
                var input = request.Items.Single(x => x.ItemNo == item.ItemNo);
                // The same device may leave again after a return, even at the same recorded time.
                var latestReturn = item.ExecutionMethod == ExecutionMethod.External
                    ? order.ExportSlips.OrderByDescending(slip => slip.SequenceNo).SelectMany(slip => slip.Items)
                        .FirstOrDefault(line => line.ServiceOrderItemId == item.Id && line.Result == ExportResult.Success)?.ReturnItem
                    : null;
                var receivedAt = latestReturn?.ReturnSlip.ReceivedAt;
                if (item.ExecutionMethod == ExecutionMethod.External && input.Result != ServiceItemStatus.NotExecuted && receivedAt is null)
                    throw Conflict("EXPORT_NOT_SUCCESSFUL", "External work requires a recorded export and return; use NotExecuted if the work did not take place.");
                if (order.OrderType == ServiceOrderType.Repair && input.Result == ServiceItemStatus.Completed
                    && latestReturn?.ConditionAtReturn == DeviceCondition.Damaged)
                    throw Conflict("REPAIR_RETURN_DAMAGED", "Thiết bị vẫn hư hỏng khi nhập lại nên chưa thể ghi nhận sửa xong.");
                var priorPeriodStatus = await maintenance.RecordResultLockedAsync(item, input.Result, input.PerformedOn, recordedAt, token);
                item.ExecutionStatus = input.Result; item.ResultDescription = Clean(input.Description);
                item.ResultRecordedByAccountId = actor; item.ResultRecordedAt = recordedAt;
                item.ResultRequestId = request.RequestId; item.Version++;
                await ReleaseAsync(order, item, request.RequestId, actor, token);
                if (item.DamageSessionId.HasValue && input.Result == ServiceItemStatus.Completed)
                    await ApplyDamageRepairResultLockedAsync(order, item, receivedAt, token);
                await AuditAsync(order, request.RequestId, actor, "ITEM_" + input.Result.ToString().ToUpperInvariant(),
                    ServiceItemStatus.InProgress, item, null, token);
                if (priorPeriodStatus is { } before)
                    await AuditAsync(order, request.RequestId, actor, before == MaintenancePeriodStatus.Missed
                        ? "MAINTENANCE_PERIOD_COMPLETED_LATE_ENTRY" : "MAINTENANCE_PERIOD_COMPLETED",
                        new { maintenancePeriodId = item.MaintenancePeriodId, status = before.ToString() }, item, null, token);
            }
            await materialWorkflow.ValidateServiceResultsAsync(order, selected, token);
            order.Version++;
            await CompleteIfFinishedAsync(order, request.RequestId, actor, null, token);
            return true;
        }, ct);

    public async Task<PagedResult<ServiceHistoryDto>> HistoryAsync(string code, ServiceHistoryQuery query, CancellationToken ct)
    {
        var actor = await RequireActorAsync(null, ct); Validate(query);
        var order = await LoadAsync(code, false, ct);
        var visible = VisibleItems(order, await GetRepairViewerAsync(actor, ct)).ToArray();
        RequireDocumentRead(visible);
        return await orders.HistoryAsync(order.Id, query, RestrictHistory(visible, order.Items.Count), ct);
    }

    public async Task<PagedResult<ServiceHistoryDto>> ExportHistoryAsync(string code, ServiceHistoryQuery query, CancellationToken ct)
    {
        var actor = await RequireActorAsync(null, ct); Validate(query);
        var order = await LoadExportAsync(code, false, ct);
        var slip = Export(order, code);
        var visible = VisibleExportItems(slip, order, await GetRepairViewerAsync(actor, ct)).ToArray();
        RequireDocumentRead(visible);
        return await orders.ExportHistoryAsync(slip.Id, query, RestrictHistory(visible, slip.Items.Count), ct);
    }

    private async Task<Guid> RequireActorAsync(string? requiredRole, CancellationToken ct)
    {
        if (current.AccountId is not { } id || current.SessionId is not { } sessionId) throw Unauthorized();
        var account = await unitOfWork.Accounts.FirstOrDefaultAsync(x => x.Id == id && !x.IsLock, ct);
        var session = await unitOfWork.AuthSessions.FirstOrDefaultAsync(x => x.Id == sessionId && x.AccountId == id
            && x.IsActive && x.ExpiresAt > clock.GetUtcNow(), ct);
        if (account is null || session is null) throw Unauthorized();
        var role = await unitOfWork.Roles.GetByIdAsync(account.RoleId, ct);
        if (role?.Code is not (RoleCodes.EquipmentManager or RoleCodes.EquipmentStaff)
            || (requiredRole is not null && role.Code != requiredRole)) throw Forbidden();
        var profile = await unitOfWork.UserProfiles.GetByIdAsync(account.UserProfileId, ct) ?? throw Forbidden();
        await equipment.RequireMemberAsync(role.Code, profile.DepartmentId, ct);
        return id;
    }

    private async Task ValidateDeviceAsync(Device device, ServiceOrderType type, CancellationToken ct)
    {
        DeviceLifecycle.RequireNotDisposed(device.DisposedAt);
        if (type == ServiceOrderType.Repair && device.Status != EntityStatus.Active)
            throw Conflict("DEVICE_LOCKED", "Thiết bị đã bị khóa và không thể lập hoặc bắt đầu phiếu sửa chữa.");
        if (device.Quantity != 1) throw Conflict("DEVICE_NOT_RECEIVED", "The device has not been received yet.");
        if (device.Condition == DeviceCondition.Missing || (type == ServiceOrderType.Maintenance && device.Condition != DeviceCondition.Good))
            throw Conflict("DEVICE_NOT_AVAILABLE", "The device condition is incompatible with this service order.");
        if (await unitOfWork.DeviceOperationHolds.ExistsForDeviceAsync(device.Id, ct)
            || await holds.ExistsAsync(x => x.DeviceId == device.Id, ct)
            || await guards.ExistsAsync(x => x.DeviceId == device.Id, ct)) throw Busy();
    }

    private async Task<bool> ReleaseAsync(ServiceOrder order, ServiceOrderItem item, Guid requestId, Guid actor, CancellationToken ct)
    {
        if (item.ExecutionStatus is null or ServiceItemStatus.InProgress || await guards.ExistsAsync(g => g.DeviceId == item.DeviceId, ct)) return false;
        var hold = await holds.FirstOrDefaultTrackedAsync(h => h.DeviceId == item.DeviceId && h.ServiceOrderItemId == item.Id && h.ServiceOrderId == order.Id, ct);
        if (hold is null) return false;
        await holds.DeleteAsync(hold, ct);
        await AuditAsync(order, requestId, actor, "HOLD_RELEASED", new { deviceCode = item.DeviceCodeSnapshot, heldAt = hold.HeldAt }, item, null, ct);
        return true;
    }

    public Task<int> ReconcileHoldsAsync(string code, ServiceTransitionRequest request, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(null, token);
            Validate(request); RequireRequest(request.RequestId);
            var order = await LoadAsync(code, true, token);
            if (order.IsPrivate) throw Conflict("INVALID_WORKFLOW_TRANSITION", "Publish the draft before reconciling holds.");
            var prior = await history.FindAsync(h => h.ServiceOrderId == order.Id && h.RequestId == request.RequestId && h.ActionCode == "HOLDS_RECONCILED", token);
            if (prior.Count != 0)
            {
                if (prior[0].ActorAccountId != actor) throw IdempotencyConflict();
                return JsonDocument.Parse(prior[0].AfterData!).RootElement.GetProperty("released").GetInt32();
            }
            RequireVersion(order.Version, request.Version);
            await transaction.LockDevicesAsync(order.Items.Select(i => i.DeviceId), token);
            var released = 0;
            foreach (var item in order.Items)
                if (await ReleaseAsync(order, item, request.RequestId, actor, token)) released++;
            await history.AddAsync(new ServiceOrderHistory { ServiceOrderId = order.Id, RequestId = request.RequestId,
                TargetKey = "ORDER", ActorAccountId = actor, ActionCode = "HOLDS_RECONCILED", Outcome = released == 0 ? AuditOutcome.NoChange : AuditOutcome.Success,
                OccurredAt = clock.GetUtcNow(), AfterData = JsonSerializer.Serialize(new { released }) }, token);
            return released;
        }, ct);

    private async Task CompleteIfFinishedAsync(ServiceOrder order, Guid requestId, Guid actor, ExportSlip? cause, CancellationToken ct)
    {
        if (order.Items.Any(x => x.ExecutionStatus is null or ServiceItemStatus.InProgress)) return;
        order.Status = ServiceWorkflowStatus.Completed; order.CompletedAt = clock.GetUtcNow();
        await AuditAsync(order, requestId, actor, "ORDER_COMPLETED", ServiceWorkflowStatus.InProgress, null, cause, ct);
        if (order.SourceRequestId is not null)
            await procurement.RefreshPurchaseForDocumentAsync(RequestDocumentKind.Repair, order.DisplayCode, actor, ct);
    }

    private Task AuditAsync(ServiceOrder order, Guid requestId, Guid actor, string action, object? before,
        ServiceOrderItem? item, ExportSlip? cause, CancellationToken ct, string? revisionReason = null)
        => history.AddAsync(new ServiceOrderHistory
        {
            RequestId = requestId, ServiceOrderId = order.Id, ServiceOrderItemId = item?.Id, RelatedExportSlipId = cause?.Id,
            TargetKey = item is null ? "ORDER" : "ITEM:" + item.Id, ActorAccountId = actor,
            ActionCode = action, Outcome = AuditOutcome.Success, OccurredAt = clock.GetUtcNow(),
            BeforeData = before is null ? null : JsonSerializer.Serialize(before),
            AfterData = revisionReason is not null
                ? JsonSerializer.Serialize(new { orderCode = order.DisplayCode, status = order.Status.ToString(), revisionReason })
                : JsonSerializer.Serialize(new { orderCode = order.DisplayCode, itemNo = item?.ItemNo,
                status = item is null ? order.Status.ToString() : item.ExecutionStatus?.ToString(),
                deviceCode = item?.DeviceCodeSnapshot, resultDescription = item?.ResultDescription, maintenancePeriodId = item?.MaintenancePeriodId, performedOn = item?.PerformedOn,
                maintenancePeriodStatus = item?.MaintenancePeriod?.Status.ToString(), relatedExportSlipCode = cause?.DisplayCode, cancelReason = order.CancelReason })
        }, ct);

    private async Task<Guid?> GetRepairViewerAsync(Guid actor, CancellationToken ct)
    {
        var account = await unitOfWork.Accounts.GetByIdAsync(actor, ct) ?? throw Forbidden();
        return (await unitOfWork.Roles.GetByIdAsync(account.RoleId, ct))?.Code == RoleCodes.EquipmentManager ? null : actor;
    }

    private static IEnumerable<ServiceOrderItem> VisibleItems(ServiceOrder order, Guid? repairViewer)
        => repairViewer is not { } viewer || order.RepairRequestAttempts.Count == 0 ? order.Items : order.Items
            .Where(item => IsAssignedRepairItem(order, item)
                && item.DamageSession?.RepairAssignees.Any(member => member.AccountId == viewer) == true);

    private static IEnumerable<ServiceOrderItem> VisibleExportItems(ExportSlip slip, ServiceOrder order, Guid? repairViewer)
        => VisibleItems(order, repairViewer).Where(item => slip.Items.Any(line => line.ServiceOrderItemId == item.Id));

    private static void RequireDocumentRead(IEnumerable<ServiceOrderItem> visible)
    {
        if (!visible.Any()) throw Missing("SERVICE_ORDER_NOT_FOUND");
    }

    private static Guid[]? RestrictHistory(ServiceOrderItem[] visible, int total)
        => visible.Length == total ? null : visible.Select(item => item.Id).ToArray();

    private static bool IsAssignedRepairItem(ServiceOrder order, ServiceOrderItem item)
        => order.RepairRequestAttempts.Any(attempt => attempt.DamageSessionId == item.DamageSessionId);

    private bool CanExecuteAssignedItem(ServiceOrder order, ServiceOrderItem item)
        => !IsAssignedRepairItem(order, item)
            || item.DamageSession?.RepairAssignees.Any(member => member.AccountId == current.AccountId) == true;

    private void RequireAssignedRepairItems(ServiceOrder order, IEnumerable<ServiceOrderItem> items)
    {
        if (items.Any(item => !CanExecuteAssignedItem(order, item))) throw Forbidden();
    }

    private async Task RequireUnassignedRepairSessionAsync(Guid sessionId, CancellationToken ct)
    {
        if (await damageSessionsForRepair.ExistsAsync(session => session.Id == sessionId && session.RepairRequestLineId != null, ct))
            throw Conflict("REPAIR_TASK_REQUIRED", "Lập phiếu từ task để lưu đúng người được phân công.");
    }

    private async Task<ServiceOrder> LoadAsync(string code, bool tracked, CancellationToken ct, bool review = false, bool itemAction = false)
    {
        var order = await orders.GetAggregateAsync(Code(code), tracked, ct) ?? throw Missing("SERVICE_ORDER_NOT_FOUND");
        if (order.IsPrivate && order.RepairRequestAttempts.Count == 0 && order.CreatedByAccountId != current.AccountId) throw Missing("SERVICE_ORDER_NOT_FOUND");
        if (tracked && !itemAction) RequireAssignedRepairItems(order, order.Items);
        if (tracked && !review) await assignment.RequireDocumentAsync(CSVC.Core.ProcurementRequests.RequestDocumentKind.Repair, order.DisplayCode, current.AccountId!.Value, ct, allowClosed: true);
        return order;
    }

    private async Task<ServiceOrder> LoadExportAsync(string code, bool tracked, CancellationToken ct, bool review = false)
    {
        var order = await orders.GetByExportCodeAsync(Code(code), tracked, ct) ?? throw Missing("EXPORT_SLIP_NOT_FOUND");
        if (tracked && !review) await assignment.RequireDocumentAsync(CSVC.Core.ProcurementRequests.RequestDocumentKind.Repair, order.DisplayCode, current.AccountId!.Value, ct, allowClosed: true);
        return order;
    }

    private Task<IReadOnlyDictionary<Guid, string>> AccountCodesAsync(IEnumerable<ServiceOrder> source, CancellationToken ct)
        => orders.AccountCodesAsync(source.SelectMany(o => new Guid?[] { o.CreatedByAccountId, o.ApprovedByAccountId, o.CanceledByAccountId, o.ExecutionStartedByAccountId }
            .Concat(o.Items.Select(i => i.ResultRecordedByAccountId))
            .Concat(o.ExportSlips.SelectMany(e => new Guid?[] { e.CreatedByAccountId, e.ApprovedByAccountId, e.CanceledByAccountId, e.LastEditedByAccountId }
                .Concat(e.Items.Select(i => i.ResultRecordedByAccountId))
                .Concat(e.Items.Select(i => (Guid?)i.ReturnItem?.ReturnSlip.ReceivedByAccountId)))))
            .Where(x => x.HasValue).Select(x => x!.Value).Distinct(), ct);
    private static string? ActorCode(IReadOnlyDictionary<Guid, string> codes, Guid? id)
        => id is { } value && codes.TryGetValue(value, out var code) ? code : null;

    private ServiceOrderDto ToDto(ServiceOrder o, IReadOnlyDictionary<Guid, string> codes, IReadOnlySet<Guid>? heldDeviceIds = null,
        Guid? repairViewer = null)
    {
        var visible = VisibleItems(o, repairViewer).OrderBy(item => item.ItemNo).ToArray();
        var allVisible = visible.Length == o.Items.Count;
        return new(o.DisplayCode, o.OrderType, o.Status, ActorCode(codes, o.CreatedByAccountId)!, o.CreatedAt,
            ActorCode(codes, o.ApprovedByAccountId), o.ApprovedAt, ActorCode(codes, o.CanceledByAccountId), o.CanceledAt,
            allVisible ? o.CancelReason : null, o.CompletedAt, allVisible ? o.Notes : null, o.Version, visible.Length,
            visible.Select(i => new ServiceOrderItemDto(i.ItemNo, i.DeviceCodeSnapshot, i.DeviceNameSnapshot,
                i.SerialSnapshot, i.ExecutionMethod, i.ExecutionStatus, i.WorkDescription, i.ResultDescription,
                ActorCode(codes, i.ResultRecordedByAccountId), i.ResultRecordedAt, i.Notes, i.Version) {
                    HeldByAnotherOrder = heldDeviceIds?.Contains(i.DeviceId),
                    CanExecute = IsAssignedRepairItem(o, i) ? CanExecuteAssignedItem(o, i) : null,
                    DamageReportCode = i.RepairDetail?.DamageReport?.ReportCode, DamageSessionId = i.DamageSessionId,
                    MaintenancePeriodId = i.MaintenancePeriodId, MaintenanceDueOn = i.MaintenancePeriod?.DueOn, PerformedOn = i.PerformedOn
                }).ToArray(),
            o.ExportSlips.Where(e => e.Items.Any(line => visible.Any(i => i.Id == line.ServiceOrderItemId)))
                .OrderBy(e => e.SequenceNo).Select(e => ToExportDto(e, o, codes, repairViewer)).ToArray()) {
                SpecializedHandlingReason = allVisible ? o.SpecializedHandlingReason : null, SourceRequestCode = o.SourceRequestCode,
                IsTaskRepair = o.RepairRequestAttempts.Count > 0,
                CanEditDraft = o.Status == ServiceWorkflowStatus.Created && (o.RepairRequestAttempts.Count > 0
                    ? o.Items.All(i => CanExecuteAssignedItem(o, i)) : o.CreatedByAccountId == current.AccountId),
                ExecutionStartedAt = o.ExecutionStartedAt, ExecutionStartedByAccountCode = ActorCode(codes, o.ExecutionStartedByAccountId),
                CanExecute = o.RepairRequestAttempts.Count > 0 ? o.Items.Any(i => IsAssignedRepairItem(o, i) && CanExecuteAssignedItem(o, i))
                    : o.SourceRequestId is null || (o.SourceRequest?.AssigneeAccountId ?? o.CreatedByAccountId) == current.AccountId };
    }

    private async Task<Guid?> ResolveDamageSessionLockedAsync(Guid deviceId, Guid? reportId, ServiceItemRequest input,
        bool linkOpenByDefault, CancellationToken ct)
    {
        var decision = reportId is { } id ? await damageDecisions.GetByIdAsync(id, ct) : null;
        var required = decision?.DamageSessionId;
        if (required.HasValue && (input.OutsideDamageSession || input.DamageSessionId is { } requested && requested != required))
            throw Conflict("DAMAGE_SESSION_REPORT_MISMATCH", "Use the damage session linked to the selected report.");

        var selected = required ?? input.DamageSessionId;
        var confirmedNotDamaged = decision?.Outcome == DamageVerificationStatus.ConfirmedNotDamaged;
        if (selected.HasValue && confirmedNotDamaged)
            throw Conflict("DAMAGE_SESSION_REPORT_MISMATCH", "The selected report was confirmed not damaged.");
        if (!selected.HasValue && (!linkOpenByDefault || input.OutsideDamageSession || confirmedNotDamaged))
            return null;

        var sessionId = selected.HasValue
            ? (await RequireOpenDamageSessionAsync(deviceId, selected.Value, ct)).Id
            : (await damageSessions.FindOpenAsync(deviceId, ct))?.Id;
        if (sessionId is { } openId && await damageSessions.HasActiveRepairAsync(openId, ct))
            throw Conflict("DAMAGE_SESSION_ACTIVE_REPAIR", "An active repair already covers this damage session.");
        return sessionId;
    }

    private async Task<DeviceDamageSession> RequireOpenDamageSessionAsync(Guid deviceId, Guid sessionId, CancellationToken ct)
    {
        var open = await damageSessions.FindOpenAsync(deviceId, ct);
        if (open?.Id != sessionId)
            throw Conflict("DAMAGE_SESSION_NOT_OPEN", "Select an open damage session for this device.");
        return open;
    }

    private static void ValidateCreate(CreateServiceOrderRequest request)
    {
        Validate(request); RequireRequest(request.RequestId);
        if (request.Items is null || request.Items.Count is < 1 or > 100)
            throw Validation("Supply 1 to 100 items.");
        foreach (var item in request.Items)
        {
            if (item is null) throw Validation("Items cannot be null.");
            Validate(item);
            if (item.MaintenancePeriodId is not null && (item.MaintenancePeriodId == Guid.Empty || request.OrderType != ServiceOrderType.Maintenance))
                throw Validation("Only maintenance items may reference a maintenance period.");
            if ((item.DamageSessionId.HasValue || item.OutsideDamageSession) && (request.OrderType != ServiceOrderType.Repair ||
                item.DamageSessionId == Guid.Empty || item.DamageSessionId.HasValue && item.OutsideDamageSession))
                throw Validation("Select a damage session or repair outside a session.");
            if (!Regex.IsMatch(Code(item.DeviceCode), BusinessCode.Pattern, RegexOptions.CultureInvariant) || Code(item.DeviceCode).Length > 32)
                throw Validation("Invalid device code.");
        }
        var all = request.Items.Select(x => Code(x.DeviceCode)).ToArray();
        if (all.Distinct().Count() != all.Length) throw Validation("Duplicate devices.");
    }

    private static string Fingerprint(CreateServiceOrderRequest r)
    {
        var hash = BaseFingerprint(r);
        if (r.Items.Any(item => item.MaintenancePeriodId.HasValue))
            hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash + "|" +
                JsonSerializer.Serialize(r.Items.Select(item => item.MaintenancePeriodId)))));
        if (r.Items.Any(item => item.DamageSessionId.HasValue || item.OutsideDamageSession))
            hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash + "|" +
                JsonSerializer.Serialize(r.Items.Select(item => new { item.DamageSessionId, item.OutsideDamageSession })))));
        return Clean(r.SpecializedHandlingReason) is { } reason
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash + "|" + reason))) : hash;
    }
    private static string BaseFingerprint(CreateServiceOrderRequest r)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Clean(r.SourceRequestCode) is null && r.Items.All(i => Clean(i.SourceLineCode) is null) ? (object)new
        {
            r.OrderType, notes = Clean(r.Notes),
            items = r.Items.Select(i => new { deviceCode = Code(i.DeviceCode), i.ExecutionMethod,
                workDescription = Clean(i.WorkDescription), notes = Clean(i.Notes), damageReportCode = Clean(i.DamageReportCode) is null ? null : Code(i.DamageReportCode) })
        } : new
        {
            sourceRequestCode = Clean(r.SourceRequestCode), r.OrderType, notes = Clean(r.Notes),
            items = r.Items.Select(i => new { sourceLineCode = Clean(i.SourceLineCode), deviceCode = Code(i.DeviceCode), i.ExecutionMethod,
                workDescription = Clean(i.WorkDescription), notes = Clean(i.Notes), damageReportCode = Clean(i.DamageReportCode) is null ? null : Code(i.DamageReportCode) })
        }))));
    private static void Validate(object value)
    {
        var results = new List<ValidationResult>();
        if (!Validator.TryValidateObject(value, new ValidationContext(value), results, true))
            throw Validation(results[0].ErrorMessage ?? "Invalid request.");
    }
    private static string Code(string? value) => value?.Trim().ToUpperInvariant() ?? "";
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().Normalize();
    private static void RequireRequest(Guid id) { if (id == Guid.Empty) throw Validation("requestId must be a non-empty UUID."); }
    private static void RequireVersion(int actual, int? expected) { if (expected is { } version && actual != version) throw Conflict("VERSION_CONFLICT", "Reload the current version."); }
    private static void RequireStatus(ServiceWorkflowStatus actual, ServiceWorkflowStatus required) { if (actual != required) throw InvalidTransition(); }
    private static UseCaseException Validation(string text) => new(FailureKind.Validation, "VALIDATION_FAILED", text);
    private static UseCaseException Unauthorized() => new(FailureKind.Unauthorized, "AUTHENTICATION_REQUIRED", "An active session is required.");
    private static UseCaseException Forbidden() => new(FailureKind.Forbidden, "WORKFLOW_ACTION_FORBIDDEN", "This action is not permitted for this account.");
    private static UseCaseException Missing(string code) => new(FailureKind.NotFound, code, "The requested record was not found.");
    private static UseCaseException Conflict(string code, string text) => new(FailureKind.Conflict, code, text);
    private static UseCaseException Busy() => Conflict("DEVICE_BUSY", "A device reservation conflicts with this operation.");
    private static UseCaseException IdempotencyConflict() => Conflict("IDEMPOTENCY_CONFLICT", "The request ID was already used with different data or a different account.");
    private static UseCaseException InvalidTransition() => Conflict("INVALID_WORKFLOW_TRANSITION", "The operation is not allowed in the current state.");
}

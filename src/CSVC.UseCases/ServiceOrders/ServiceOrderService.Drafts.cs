using System.Text.Json;
using CSVC.Core.Accounts;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.ServiceOrders.DTOs;

namespace CSVC.UseCases.ServiceOrders;

public sealed partial class ServiceOrderService
{
    public Task WithdrawForRevisionAsync(string code, ServiceTransitionRequest request, CancellationToken ct)
    {
        Validate(request);
        return ReopenDraftAsync(code, request.RequestId, request.Version, null, ct);
    }

    public Task ReturnForRevisionAsync(string code, ReturnServiceOrderRequest request, CancellationToken ct)
    {
        Validate(request);
        var reason = Clean(request.Reason) ?? throw Validation("A revision reason is required.");
        return ReopenDraftAsync(code, request.RequestId, request.Version, reason, ct);
    }

    private Task ReopenDraftAsync(string code, Guid requestId, int? version, string? reason, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var returning = reason is not null;
            var actor = await RequireActorAsync(returning ? RoleCodes.EquipmentManager : null, token);
            RequireRequest(requestId);
            if (version is null) throw Validation("The order version is required.");
            var order = await orders.GetAggregateAsync(Code(code), true, token) ?? throw Missing("SERVICE_ORDER_NOT_FOUND");
            var action = returning ? "DRAFT_RETURNED" : "DRAFT_WITHDRAWN";
            var prior = await history.FirstOrDefaultAsync(h => h.ServiceOrderId == order.Id
                && h.RequestId == requestId && h.ActionCode == action, token);
            // A manager can retry their return after the order becomes private.
            if (order.IsPrivate && order.CreatedByAccountId != actor && prior?.ActorAccountId != actor)
                throw Missing("SERVICE_ORDER_NOT_FOUND");
            if (!returning && order.CreatedByAccountId != actor) throw Forbidden();
            if (prior is not null)
            {
                using var before = JsonDocument.Parse(prior.BeforeData!);
                using var after = JsonDocument.Parse(prior.AfterData!);
                var priorReason = after.RootElement.TryGetProperty("revisionReason", out var value) ? value.GetString() : null;
                if (prior.ActorAccountId != actor || before.RootElement.GetProperty("version").GetInt32() != version
                    || priorReason != reason)
                    throw IdempotencyConflict();
                return true;
            }

            RequireVersion(order.Version, version);
            RequireStatus(order.Status, ServiceWorkflowStatus.PendingApproval);
            if (order.SourceRequestId is not null)
                throw Conflict("INVALID_WORKFLOW_TRANSITION", "Orders linked to a source request cannot be reopened as drafts.");
            var beforeRevision = new { status = order.Status.ToString(), version = order.Version };
            order.Status = ServiceWorkflowStatus.Created;
            order.IsPrivate = true;
            order.Version++;
            await AuditAsync(order, requestId, actor, action, beforeRevision, null, null, token, revisionReason: reason);
            return true;
        }, ct);

    public Task<ServiceOrderDto> EditDraftAsync(string code, EditServiceOrderDraftRequest request, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(null, token);
            Validate(request);
            var order = await LoadAsync(code, true, token);
            var assigned = order.RepairRequestAttempts.Count > 0;
            if (!assigned && order.CreatedByAccountId != actor) throw Forbidden();
            var input = new CreateServiceOrderRequest
            {
                RequestId = request.RequestId, OrderType = order.OrderType, Items = request.Items, Notes = request.Notes
            };
            ValidateCreate(input);
            if (input.Items.Any(item => Clean(item.SourceLineCode) is not null))
                throw Validation("Source line codes require a source request.");
            var requestHash = Fingerprint(input);
            var prior = await history.FirstOrDefaultAsync(h => h.ServiceOrderId == order.Id
                && h.RequestId == request.RequestId && h.ActionCode == "DRAFT_SAVED", token);
            if (prior is not null)
            {
                using var before = JsonDocument.Parse(prior.BeforeData!);
                if (prior.ActorAccountId != actor || before.RootElement.GetProperty("requestHash").GetString() != requestHash
                    || before.RootElement.GetProperty("version").GetInt32() != request.Version)
                    throw IdempotencyConflict();
                return ToDto(order, await AccountCodesAsync([order], token));
            }
            RequireStatus(order.Status, ServiceWorkflowStatus.Created);
            RequireVersion(order.Version, request.Version);
            var beforeEdit = new { version = order.Version, requestHash };

            if (assigned)
            {
                if (input.Items.Count != order.Items.Count)
                    throw Validation("Giữ nguyên các thiết bị đã liên kết với task.");
                foreach (var item in order.Items)
                {
                    var updated = input.Items.SingleOrDefault(candidate => candidate.DamageSessionId == item.DamageSessionId
                        && Code(candidate.DeviceCode) == item.DeviceCodeSnapshot);
                    if (updated is null) throw Validation("Giữ nguyên các thiết bị đã liên kết với task.");
                    item.ExecutionMethod = updated.ExecutionMethod;
                    item.WorkDescription = Clean(updated.WorkDescription);
                    item.Notes = Clean(updated.Notes);
                    var report = Clean(updated.DamageReportCode) is not { } reportCode ? null :
                        await damageReports.FirstOrDefaultTrackedAsync(r => r.ReportCode == Code(reportCode) && r.DeviceId == item.DeviceId, token)
                        ?? throw Validation("Báo hỏng phải thuộc thiết bị đã chọn.");
                    await ResolveDamageSessionLockedAsync(item.DeviceId, report?.Id, updated, true, token);
                    item.RepairDetail ??= new();
                    item.RepairDetail.DamageReportId = report?.Id;
                    item.RepairDetail.DamageReport = report;
                    item.Version++;
                }
            }
            else
            {
                orders.RemoveDraftItems(order);
                // Flush deletes before reusing item numbers and device keys within this transaction.
                await unitOfWork.CommitAsync(token);
                await PopulateItemsAsync(order, input.Items, linkOpenByDefault: true, token);
            }
            order.Notes = Clean(request.Notes);
            order.Version++;
            await AuditAsync(order, request.RequestId, actor, "DRAFT_SAVED", beforeEdit, null, null, token);
            return ToDto(order, await AccountCodesAsync([order], token));
        }, ct);

    public Task SubmitDraftAsync(string code, ServiceTransitionRequest request, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(null, token);
            Validate(request);
            RequireRequest(request.RequestId);
            var order = await LoadAsync(code, true, token);
            var assigned = order.RepairRequestAttempts.Count > 0;
            if (!assigned && order.CreatedByAccountId != actor) throw Forbidden();
            var action = assigned ? "ASSIGNED_REPAIR_STARTED" : "DRAFT_SUBMITTED";
            var prior = await history.FirstOrDefaultAsync(h => h.ServiceOrderId == order.Id && h.RequestId == request.RequestId
                && h.ActionCode == action, token);
            if (prior is not null)
            {
                if (prior.ActorAccountId != actor) throw IdempotencyConflict();
                return true;
            }
            RequireStatus(order.Status, ServiceWorkflowStatus.Created);
            RequireVersion(order.Version, request.Version);

            await transaction.LockDevicesAsync(order.Items.Select(item => item.DeviceId), token);
            foreach (var item in order.Items)
            {
                var device = await unitOfWork.Devices.GetByIdAsync(item.DeviceId, token) ?? throw Missing("DEVICE_NOT_FOUND");
                await ValidateDeviceAsync(device, order.OrderType, token);
                if (item.MaintenancePeriodId is { } periodId)
                {
                    await maintenance.AdvanceLockedAsync(device, token);
                    await maintenance.RequireDueLockedAsync(periodId, device, true, token);
                }
                if (item.DamageSessionId is { } sessionId)
                {
                    await RequireOpenDamageSessionAsync(device.Id, sessionId, token);
                    if (!assigned) await RequireUnassignedRepairSessionAsync(sessionId, token);
                    if (await damageSessions.HasActiveRepairAsync(sessionId, token))
                        throw Conflict("DAMAGE_SESSION_ACTIVE_REPAIR", "An active repair already covers this damage session.");
                }
            }

            if (assigned)
            {
                var approvers = order.Items.Select(item => item.DamageSession?.RepairAssignedByAccountId).Distinct().ToArray();
                if (approvers.Length != 1 || approvers[0] is not { } approver)
                    throw Conflict("REPAIR_TASK_ASSIGNMENT_CHANGED", "Phân công đã thay đổi. Kiểm tra lại các task trước khi bắt đầu.");
                var now = clock.GetUtcNow();
                // Advance through the existing database transition inside this transaction.
                // The intermediate status stays invisible to callers.
                order.Status = ServiceWorkflowStatus.PendingApproval;
                order.IsPrivate = false;
                await unitOfWork.CommitAsync(token);
                AuthorizeAssignedRepair(order, approver, request.RequestId, now);
                await BeginExecutionAsync(order, request.RequestId, actor, approver, now, token, ServiceWorkflowStatus.Created);
                return true;
            }
            order.Status = ServiceWorkflowStatus.PendingApproval;
            order.IsPrivate = false;
            order.Version++;
            await AuditAsync(order, request.RequestId, actor, "DRAFT_SUBMITTED", ServiceWorkflowStatus.Created, null, null, token);
            return true;
        }, ct);
}

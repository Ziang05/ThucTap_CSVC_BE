using CSVC.Core.Common;
using CSVC.Core.DamageReports;
using CSVC.Core.Devices;
using CSVC.Core.RepairRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Common;
using CSVC.UseCases.RepairRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed class RepairTaskRepository(CsvcDbContext context) : IRepairTaskRepository
{
    private IQueryable<RepairTaskDevice> TaskDevices() =>
        from device in context.Devices
        let heldFor = context.DeviceOperationHolds.Where(hold => hold.DeviceId == device.Id)
            .Select(hold => (DeviceOperationKind?)hold.OperationKind).FirstOrDefault()
        select new RepairTaskDevice
        {
            Id = device.Id, DepartmentId = device.DepartmentId, DeviceCode = device.DeviceCode,
            Name = device.Name, Condition = device.Condition,
            CreationBlock = device.Status != EntityStatus.Active ? RepairTaskCreationBlock.DeviceLocked
                : device.Quantity != 1 ? RepairTaskCreationBlock.DeviceNotReceived
                : device.Condition == DeviceCondition.Missing ? RepairTaskCreationBlock.DeviceMissing
                : context.Set<ExportDeviceGuard>().Any(hold => hold.DeviceId == device.Id) ? RepairTaskCreationBlock.DeviceInExport
                : heldFor == DeviceOperationKind.Loan ? RepairTaskCreationBlock.DeviceInLoan
                : heldFor == DeviceOperationKind.Transfer ? RepairTaskCreationBlock.DeviceInTransfer
                : heldFor == DeviceOperationKind.Receipt ? RepairTaskCreationBlock.DeviceInReceipt
                : heldFor != null || context.Set<ServiceOrderDeviceHold>().Any(hold => hold.DeviceId == device.Id)
                    ? RepairTaskCreationBlock.DeviceInService
                : null
        };

    public async Task<IReadOnlyDictionary<Guid, RepairTaskDevice>> GetDevicesAsync(Guid[] deviceIds, CancellationToken ct)
        => await TaskDevices().Where(device => deviceIds.Contains(device.Id)).ToDictionaryAsync(device => device.Id, ct);

    public async Task<PagedResult<RepairTaskRow>> ListAsync(RepairTaskQuery query, Guid viewerId,
        Guid? assigneeId, Guid? requestingDepartmentId, CancellationToken ct)
    {
        var term = query.Search?.Trim().ToUpperInvariant() ?? "";
        var departmentCode = query.DepartmentCode?.Trim().ToUpperInvariant() ?? "";
        var assigneeTerm = query.Assignee?.Trim().ToUpperInvariant() ?? "";
        var orderCode = query.OrderCode?.Trim().ToUpperInvariant() ?? "";
        var canManageOrders = !requestingDepartmentId.HasValue;
        var orderItems =
            from item in context.ServiceOrderItems
            join order in context.ServiceOrders on item.ServiceOrderId equals order.Id
            where item.DamageSessionId != null && order.OrderType == ServiceOrderType.Repair
                && (!order.IsPrivate || order.CreatedByAccountId == viewerId
                    || canManageOrders && order.RepairRequestAttempts.Any(a => a.DamageSessionId == item.DamageSessionId)
                    && (assigneeId == null || context.Set<DamageSessionRepairAssignee>().Any(member =>
                        member.DamageSessionId == item.DamageSessionId && member.AccountId == viewerId)))
            select new
            {
                SessionId = item.DamageSessionId!.Value, OrderId = order.Id, OrderCode = order.DisplayCode,
                item.ItemNo, order.Status, Result = item.ExecutionStatus, Method = item.ExecutionMethod, order.CreatedAt,
                AwaitingReturn = context.Set<ExportSlipItem>().Any(export => export.ServiceOrderItemId == item.Id
                    && export.Result == ExportResult.Success && export.ReturnItem == null)
            };

        var members =
            from member in context.Set<DamageSessionRepairAssignee>()
            join account in context.Accounts on member.AccountId equals account.Id
            join profile in context.UserProfiles on account.UserProfileId equals profile.Id
            select new { member.DamageSessionId, member.AccountId, Code = account.AccountCode, Name = profile.FullName };

        var visibleOrders = orderItems;
        if (!canManageOrders)
        {
            visibleOrders = visibleOrders.Where(item => context.Set<RepairRequestAttempt>().Any(attempt =>
                attempt.DamageSessionId == item.SessionId && attempt.OrderId == item.OrderId
                && context.Set<DeviceDamageSession>().Any(session => session.Id == item.SessionId
                    && session.RepairRequestLineId == attempt.LineId)));
        }

        var activeOrders = orderItems.Where(item => item.Status != ServiceWorkflowStatus.Canceled);
        var tasks =
            from session in context.Set<DeviceDamageSession>()
            join device in TaskDevices() on session.DeviceId equals device.Id
            join line in context.Set<RepairRequestLine>() on session.RepairRequestLineId equals (Guid?)line.Id into lines
            from line in lines.DefaultIfEmpty()
            join request in context.Set<RepairRequest>() on (Guid?)line.RequestId equals (Guid?)request.Id into requests
            from request in requests.DefaultIfEmpty()
            join department in context.Departments on ((Guid?)request.DepartmentId ?? device.DepartmentId) equals department.Id
            join assignee in context.Accounts on session.RepairAssigneeAccountId equals (Guid?)assignee.Id into assignees
            from assignee in assignees.DefaultIfEmpty()
            join profile in context.UserProfiles on (Guid?)assignee.UserProfileId equals (Guid?)profile.Id into profiles
            from profile in profiles.DefaultIfEmpty()
            let assignedToViewer = members.Any(member => member.DamageSessionId == session.Id && member.AccountId == assigneeId)
            where (assigneeId == null || assignedToViewer || session.RepairRequestLineId == null)
                && (requestingDepartmentId == null || department.Id == requestingDepartmentId)
                && (term == "" || device.DeviceCode.Contains(term) || device.Name.ToUpper().Contains(term)
                    || request.Code.Contains(term) || request.Title.ToUpper().Contains(term)
                    || visibleOrders.Any(item => item.SessionId == session.Id && item.OrderCode.Contains(term))
                    || members.Any(member => member.DamageSessionId == session.Id
                        && (member.Name.ToUpper().Contains(term) || member.Code.Contains(term))))
                && (departmentCode == "" || department.Code == departmentCode)
                && (assigneeTerm == "" || members.Any(member => member.DamageSessionId == session.Id
                    && (member.Name.ToUpper().Contains(assigneeTerm) || member.Code.Contains(assigneeTerm))))
                && (query.Assigned == null || (session.RepairAssigneeAccountId != null) == query.Assigned)
            let latestResult = activeOrders.Where(item => item.SessionId == session.Id).OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.OrderCode)
                .Select(item => item.Result).FirstOrDefault()
            let awaitingReturn = activeOrders.Any(item => item.SessionId == session.Id && item.AwaitingReturn)
            let requestClosed = request.ClosedAt != null
            let stopped = line != null && line.Stopped
            // A new request can close a previous session without resolving its failed repair.
            let completed = latestResult == ServiceItemStatus.Completed || session.ClosedAt != null && !requestClosed
            let inProgress = activeOrders.Any(item => item.SessionId == session.Id && item.Result == ServiceItemStatus.InProgress)
            let pendingApproval = activeOrders.Any(item => item.SessionId == session.Id && item.Status == ServiceWorkflowStatus.PendingApproval)
            let hasDraft = activeOrders.Any(item => item.SessionId == session.Id && item.Status == ServiceWorkflowStatus.Created)
            select new
            {
                session.Id, LineId = session.RepairRequestLineId, RequestCode = request.Code, RequestTitle = request.Title, WorkDescription = line.Description,
                device.DeviceCode, DeviceName = device.Name, DepartmentCode = department.Code,
                AssigneeCode = assignee.AccountCode, AssigneeName = profile.FullName, session.OpenedAt,
                AssignedAt = session.RepairAssignedAt, SortAt = session.RepairAssignedAt ?? session.OpenedAt, RequestClosed = requestClosed,
                Status = stopped ? RepairTaskStatus.Stopped
                    : completed ? RepairTaskStatus.Completed
                    : awaitingReturn ? RepairTaskStatus.AwaitingReturn
                    : inProgress ? RepairTaskStatus.InProgress
                    : pendingApproval ? RepairTaskStatus.PendingApproval
                    : hasDraft ? RepairTaskStatus.Draft
                    : latestResult == ServiceItemStatus.Failed ? RepairTaskStatus.Failed
                    : latestResult == ServiceItemStatus.NotExecuted ? RepairTaskStatus.NotExecuted
                    : session.RepairAssigneeAccountId == null ? RepairTaskStatus.Unassigned : RepairTaskStatus.Assigned,
                CreationBlock = !canManageOrders ? (RepairTaskCreationBlock?)RepairTaskCreationBlock.NoPermission
                    : stopped ? RepairTaskCreationBlock.Stopped
                    : completed ? RepairTaskCreationBlock.Completed
                    : requestClosed ? RepairTaskCreationBlock.RequestClosed
                    : awaitingReturn ? RepairTaskCreationBlock.AwaitingReturn
                    : inProgress ? RepairTaskCreationBlock.OrderInProgress
                    : pendingApproval ? RepairTaskCreationBlock.PendingApproval
                    : hasDraft ? RepairTaskCreationBlock.DraftExists
                    : session.RepairRequestLineId != null && !assignedToViewer
                        ? RepairTaskCreationBlock.AssigneeRequired
                    : device.CreationBlock ?? (session.RepairRequestLineId == null && device.Condition != DeviceCondition.Damaged
                        ? RepairTaskCreationBlock.DeviceNotDamaged : null)
            };

        if (query.OpenOnly)
            tasks = tasks.Where(x => !x.RequestClosed && x.Status != RepairTaskStatus.Completed && x.Status != RepairTaskStatus.Stopped);
        if (query.Status is { } status) tasks = tasks.Where(x => x.Status == status);

        if (query.TaskFrom is { } from)
        {
            var start = from.ToUniversalTime();
            tasks = tasks.Where(x => x.SortAt >= start);
        }
        if (query.TaskTo is { } to)
        {
            var end = to.ToUniversalTime();
            tasks = tasks.Where(x => x.SortAt <= end);
        }
        if (query.HasOrder is { } hasOrder)
            tasks = tasks.Where(x => visibleOrders.Any(item => item.SessionId == x.Id) == hasOrder);
        var method = query.Method;
        var result = query.Result;
        if (orderCode.Length > 0 || method.HasValue || result.HasValue)
            tasks = tasks.Where(x => visibleOrders.Any(item => item.SessionId == x.Id
                && (orderCode == "" || item.OrderCode.Contains(orderCode))
                && (method == null || item.Method == method)
                && (result == null || item.Result == result)));

        var count = await tasks.CountAsync(ct);
        var sorted = query.SortBy switch
        {
            RepairTaskSort.Device => query.Descending ? tasks.OrderByDescending(x => x.DeviceName) : tasks.OrderBy(x => x.DeviceName),
            RepairTaskSort.Department => query.Descending ? tasks.OrderByDescending(x => x.DepartmentCode) : tasks.OrderBy(x => x.DepartmentCode),
            RepairTaskSort.Status => query.Descending ? tasks.OrderByDescending(x => x.Status) : tasks.OrderBy(x => x.Status),
            _ => query.Descending ? tasks.OrderByDescending(x => x.SortAt) : tasks.OrderBy(x => x.SortAt)
        };
        var page = await sorted.ThenBy(x => x.Id).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        var ids = page.Select(x => x.Id).ToArray();
        var attached = ids.Length > 0
            ? await visibleOrders.Where(item => ids.Contains(item.SessionId)).OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.OrderCode).ToListAsync(ct)
            : [];
        var byTask = attached.ToLookup(item => item.SessionId, item =>
            new RepairTaskOrderRow(item.OrderCode, item.ItemNo, item.Status, item.Result, item.Method));
        var teams = ids.Length == 0 ? [] : await members.Where(x => ids.Contains(x.DamageSessionId))
            .OrderBy(x => x.Code).ToListAsync(ct);
        var bySession = teams.ToLookup(x => x.DamageSessionId, x => new RepairOption(x.Code, x.Name));
        var items = page.Select(x => new RepairTaskRow(x.Id, x.LineId, x.RequestCode, x.RequestTitle, x.DeviceCode, x.DeviceName,
            x.DepartmentCode, x.AssigneeCode, x.AssigneeName, x.OpenedAt, x.AssignedAt, x.Status, x.CreationBlock is null,
            byTask[x.Id].ToArray()) { CreationBlock = x.CreationBlock, WorkDescription = x.WorkDescription, Assignees = bySession[x.Id].ToArray() }).ToArray();
        return new(items, count, query.Page, query.PageSize);
    }
}

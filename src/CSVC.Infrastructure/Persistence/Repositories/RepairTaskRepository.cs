using CSVC.Core.DamageReports;
using CSVC.Core.RepairRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Common;
using CSVC.UseCases.RepairRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed class RepairTaskRepository(CsvcDbContext context) : IRepairTaskRepository
{
    public async Task<PagedResult<RepairTaskRow>> ListAsync(RepairTaskQuery query, Guid? assigneeId, Guid? requestingDepartmentId, CancellationToken ct)
    {
        var term = query.Search?.Trim().ToUpperInvariant();
        var assignedTasks =
            from session in context.Set<DeviceDamageSession>()
            join line in context.Set<RepairRequestLine>() on session.RepairRequestLineId equals (Guid?)line.Id
            join request in context.Set<RepairRequest>() on line.RequestId equals request.Id
            join department in context.Departments on request.DepartmentId equals department.Id
            join device in context.Devices on session.DeviceId equals device.Id
            join assignee in context.Accounts on session.RepairAssigneeAccountId equals (Guid?)assignee.Id
            join profile in context.UserProfiles on assignee.UserProfileId equals profile.Id
            where (assigneeId == null || assignee.Id == assigneeId)
                && (requestingDepartmentId == null || request.DepartmentId == requestingDepartmentId)
                && (term == null || term == "" || device.DeviceCode.Contains(term) || device.Name.ToUpper().Contains(term)
                    || request.Code.Contains(term) || profile.FullName.ToUpper().Contains(term) || assignee.AccountCode.Contains(term))
            let result =
                (from attempt in context.Set<RepairRequestAttempt>()
                 join order in context.ServiceOrders on attempt.OrderId equals order.Id
                 join item in context.ServiceOrderItems on order.Id equals item.ServiceOrderId
                 where attempt.DamageSessionId == session.Id && attempt.LineId == line.Id
                     && order.Status != ServiceWorkflowStatus.Canceled
                 orderby attempt.Number descending
                 select item.ExecutionStatus).FirstOrDefault()
            let awaitingReturn =
                (from attempt in context.Set<RepairRequestAttempt>()
                 join item in context.ServiceOrderItems on attempt.OrderId equals item.ServiceOrderId
                 join export in context.Set<ExportSlipItem>() on item.Id equals export.ServiceOrderItemId
                 join guard in context.Set<ExportDeviceGuard>() on export.Id equals guard.ExportSlipItemId
                 where attempt.DamageSessionId == session.Id && attempt.LineId == line.Id
                     && guard.GuardState == ExportGuardState.AwaitingReturn
                 select guard.DeviceId).Any()
            select new
            {
                session.Id, LineId = line.Id, RequestCode = request.Code, RequestTitle = request.Title,
                device.DeviceCode, DeviceName = device.Name, DepartmentCode = department.Code,
                AssigneeCode = assignee.AccountCode, AssigneeName = profile.FullName, AssignedAt = session.RepairAssignedAt!.Value,
                Status = line.Stopped ? RepairTaskStatus.Stopped
                    : session.ClosedAt != null || result == ServiceItemStatus.Completed ? RepairTaskStatus.Completed
                    : awaitingReturn ? RepairTaskStatus.AwaitingReturn
                    : result == ServiceItemStatus.Failed ? RepairTaskStatus.Failed
                    : result == ServiceItemStatus.NotExecuted ? RepairTaskStatus.NotExecuted
                    : result == ServiceItemStatus.InProgress ? RepairTaskStatus.InProgress : RepairTaskStatus.Assigned
            };

        if (query.Status is { } status) assignedTasks = assignedTasks.Where(x => x.Status == status);
        var count = await assignedTasks.CountAsync(ct);
        var sorted = query.Descending ? assignedTasks.OrderByDescending(x => x.AssignedAt) : assignedTasks.OrderBy(x => x.AssignedAt);
        var items = await sorted.ThenBy(x => x.Id).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new RepairTaskRow(x.Id, x.LineId, x.RequestCode, x.RequestTitle,
                x.DeviceCode, x.DeviceName, x.DepartmentCode, x.AssigneeCode, x.AssigneeName, x.AssignedAt, x.Status))
            .ToListAsync(ct);
        return new(items, count, query.Page, query.PageSize);
    }
}

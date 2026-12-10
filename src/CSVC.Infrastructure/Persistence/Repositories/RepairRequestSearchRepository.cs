using CSVC.Core.DamageReports;
using CSVC.Core.RepairRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Common;
using CSVC.UseCases.RepairRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed class RepairRequestSearchRepository(CsvcDbContext context) : IRepairRequestSearchRepository
{
    public async Task<PagedResult<RepairRequestListRow>> SearchAsync(RepairRequestSearchQuery query, Guid? assigneeScope,
        Guid? departmentScope, CancellationToken ct)
    {
        var term = query.Search?.Trim().ToUpperInvariant() ?? "";
        var assignee = query.Assignee?.Trim().ToUpperInvariant() ?? "";
        var departmentCode = query.DepartmentCode?.Trim().ToUpperInvariant() ?? "";
        var createdFrom = query.CreatedFrom?.ToUniversalTime();
        var createdTo = query.CreatedTo?.ToUniversalTime();

        var members =
            from member in context.Set<DamageSessionRepairAssignee>()
            join account in context.Accounts on member.AccountId equals account.Id
            join profile in context.UserProfiles on account.UserProfileId equals profile.Id
            select new { member.DamageSessionId, member.AccountId, account.AccountCode, profile.FullName };
        var requestLines =
            from line in context.Set<RepairRequestLine>()
            join device in context.Devices on line.DeviceId equals device.Id
            join session in context.Set<DeviceDamageSession>() on (Guid?)line.Id equals session.RepairRequestLineId into sessions
            from session in sessions.DefaultIfEmpty()
            select new
            {
                line.Id, line.RequestId, line.Stopped, device.DeviceCode, DeviceName = device.Name,
                SessionId = (Guid?)session.Id,
            };

        var visibleLines = requestLines.Where(line => assigneeScope == null || members.Any(member =>
            member.DamageSessionId == line.SessionId && member.AccountId == assigneeScope));

        var attempts =
            from attempt in context.Set<RepairRequestAttempt>()
            join order in context.ServiceOrders on attempt.OrderId equals order.Id
            join item in context.ServiceOrderItems on order.Id equals item.ServiceOrderId
            where order.Status != ServiceWorkflowStatus.Canceled && item.DamageSessionId == attempt.DamageSessionId
            select new { attempt.LineId, attempt.Number, order.Status, item.ExecutionStatus };

        var requests =
            from request in context.Set<RepairRequest>()
            join department in context.Departments on request.DepartmentId equals department.Id
            where (departmentScope == null || request.DepartmentId == departmentScope)
                && (departmentCode == "" || department.Code == departmentCode)
                && (createdFrom == null || request.CreatedAt >= createdFrom)
                && (createdTo == null || request.CreatedAt <= createdTo)
                && (assigneeScope == null || visibleLines.Any(line => line.RequestId == request.Id))
                && (term == "" || request.Code.Contains(term) || request.Title.ToUpper().Contains(term)
                    || visibleLines.Any(line => line.RequestId == request.Id
                        && (line.DeviceCode.Contains(term) || line.DeviceName.ToUpper().Contains(term))))
                && (assignee == "" || visibleLines.Any(line => line.RequestId == request.Id
                    && members.Any(member => member.DamageSessionId == line.SessionId
                        && (member.AccountCode.Contains(assignee) || member.FullName.ToUpper().Contains(assignee)))))
            let deviceCount = requestLines.Count(line => line.RequestId == request.Id)
            let assignedCount = requestLines.Count(line => line.RequestId == request.Id && line.SessionId != null)
            let unassignedCount = request.ClosedAt == null ? requestLines.Count(line => line.RequestId == request.Id && line.SessionId == null && !line.Stopped) : 0
            let resultCount = requestLines.Count(line => line.RequestId == request.Id
                && attempts.Where(attempt => attempt.LineId == line.Id).OrderByDescending(attempt => attempt.Number)
                    .Select(attempt => (attempt.Status == ServiceWorkflowStatus.Completed || attempt.Status == ServiceWorkflowStatus.InProgress)
                        && (attempt.ExecutionStatus == ServiceItemStatus.Completed || attempt.ExecutionStatus == ServiceItemStatus.Failed
                            || attempt.ExecutionStatus == ServiceItemStatus.NotExecuted))
                    .FirstOrDefault())
            let hasStoppedLines = requestLines.Any(line => line.RequestId == request.Id && line.Stopped)
            let hasAttempt = requestLines.Any(line => line.RequestId == request.Id && attempts.Any(attempt => attempt.LineId == line.Id))
            select new
            {
                request.Code, request.Title, DepartmentCode = department.Code, DepartmentName = department.Name,
                request.CreatedAt, DeviceCount = deviceCount, AssignedCount = assignedCount, UnassignedCount = unassignedCount, ResultCount = resultCount,
                Status = request.ClosedAt != null ? hasStoppedLines ? RepairRequestListStatus.ClosedEarly : RepairRequestListStatus.Closed
                    : assignedCount == 0 ? RepairRequestListStatus.AwaitingAssignment
                    : deviceCount > 0 && resultCount == deviceCount ? RepairRequestListStatus.ReadyToClose
                    : hasAttempt ? RepairRequestListStatus.InProgress : RepairRequestListStatus.Assigned
            };

        if (query.Status is { } status) requests = requests.Where(row => row.Status == status);
        requests = query.Assignment switch
        {
            RepairRequestAssignmentFilter.NeedsAssignment => requests.Where(row => row.UnassignedCount > 0),
            RepairRequestAssignmentFilter.Unassigned => requests.Where(row => row.AssignedCount == 0),
            RepairRequestAssignmentFilter.Partial => requests.Where(row => row.AssignedCount > 0 && row.AssignedCount < row.DeviceCount),
            RepairRequestAssignmentFilter.FullyAssigned => requests.Where(row => row.DeviceCount > 0 && row.AssignedCount == row.DeviceCount),
            _ => requests
        };

        var count = await requests.CountAsync(ct);
        var sorted = (query.SortBy, query.Descending) switch
        {
            (RepairRequestSort.Title, false) => requests.OrderBy(row => row.Title),
            (RepairRequestSort.Title, true) => requests.OrderByDescending(row => row.Title),
            (RepairRequestSort.Code, false) => requests.OrderBy(row => row.Code),
            (RepairRequestSort.Code, true) => requests.OrderByDescending(row => row.Code),
            (RepairRequestSort.Department, false) => requests.OrderBy(row => row.DepartmentName),
            (RepairRequestSort.Department, true) => requests.OrderByDescending(row => row.DepartmentName),
            (RepairRequestSort.Status, false) => requests.OrderBy(row => row.Status),
            (RepairRequestSort.Status, true) => requests.OrderByDescending(row => row.Status),
            (RepairRequestSort.Results, false) => requests.OrderBy(row => row.ResultCount),
            (RepairRequestSort.Results, true) => requests.OrderByDescending(row => row.ResultCount),
            (_, false) => requests.OrderBy(row => row.CreatedAt),
            (_, true) => requests.OrderByDescending(row => row.CreatedAt)
        };
        var items = await sorted.ThenBy(row => row.Code).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(row => new RepairRequestListRow(row.Code, row.Title, row.DepartmentCode, row.DepartmentName,
                row.CreatedAt, row.Status, row.DeviceCount, row.AssignedCount, row.ResultCount, row.UnassignedCount))
            .ToListAsync(ct);
        return new(items, count, query.Page, query.PageSize);
    }
}

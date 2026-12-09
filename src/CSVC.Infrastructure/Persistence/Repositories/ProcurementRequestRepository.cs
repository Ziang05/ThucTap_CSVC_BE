using CSVC.Core.ProcurementRequests;
using CSVC.UseCases.Common;
using CSVC.UseCases.ProcurementRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed class ProcurementRequestRepository(CsvcDbContext db) : IProcurementRequestRepository
{
    public Task<ProcurementRequest?> GetAsync(string code, bool tracked, CancellationToken ct)
        => (tracked ? db.Set<ProcurementRequest>() : db.Set<ProcurementRequest>().AsNoTracking()).Include(x => x.Lines).Include(x => x.ParentRequest).Include(x => x.Tasks)
            .SingleOrDefaultAsync(x => x.DisplayCode == code.Trim().ToUpperInvariant(), ct);
    public Task<ProcurementRequest?> GetBySourceAsync(string source, string externalCode, CancellationToken ct)
        => db.Set<ProcurementRequest>().Include(x => x.Lines).Include(x => x.ParentRequest).Include(x => x.Tasks).SingleOrDefaultAsync(x => x.ParentRequestId == null && x.Source == source && x.ExternalCode == externalCode, ct);
    public async Task<PagedResult<ProcurementSummary>> ListAsync(ProcurementQuery query, CancellationToken ct, string? departmentCode = null, Guid? assigneeId = null)
    {
        var source = db.Set<ProcurementRequest>().AsNoTracking();
        source = source.Where(x => query.TasksOnly ? x.ParentRequestId != null : x.ParentRequestId == null);
        if (!string.IsNullOrWhiteSpace(query.ParentRequestCode))
        {
            var parentCode = query.ParentRequestCode.Trim().ToUpperInvariant();
            source = source.Where(x => x.ParentRequest != null && x.ParentRequest.DisplayCode == parentCode);
        }
        if (departmentCode is not null) source = source.Where(x => x.RequestingDepartmentCode == departmentCode);
        if (!string.IsNullOrWhiteSpace(query.RequestingDepartmentCode))
        {
            var requestedDepartment = query.RequestingDepartmentCode.Trim().ToUpperInvariant();
            source = source.Where(x => x.RequestingDepartmentCode == requestedDepartment);
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLowerInvariant();
            source = source.Where(x => x.DisplayCode.ToLower().Contains(term) || x.ExternalCode.ToLower().Contains(term) || x.Title.ToLower().Contains(term));
        }
        if (query.RequestType is { } type) source = source.Where(x => x.RequestType == type);
        if (query.Status is { } status) source = source.Where(x =>
            (x.Tasks.Any() && x.Status != ProcurementRequestStatus.Cancelled && x.Status != ProcurementRequestStatus.Completed
                ? x.Tasks.Count() < x.Lines.Count() && x.Tasks.Any(t => t.TaskGroupKey != null && t.TaskGroupKey.StartsWith(ProcurementRequest.RepairLineTaskPrefix))
                    ? ProcurementRequestStatus.InProgress
                : x.Tasks.All(t => t.Status == ProcurementRequestStatus.Cancelled) ? ProcurementRequestStatus.Cancelled
                : x.Tasks.All(t => t.Status == ProcurementRequestStatus.Completed) ? ProcurementRequestStatus.Completed
                : x.Tasks.Any(t => t.AssigneeAccountId != null || t.Status != ProcurementRequestStatus.Received) ? ProcurementRequestStatus.InProgress
                : ProcurementRequestStatus.Received : x.Status) == status);
        if (query.RequiresReview is { } review) source = source.Where(x => x.RequiresReview == review);
        if (query.Assigned) source = source.Where(x => x.AssigneeAccountId != null || x.Tasks.Any(t => t.AssigneeAccountId != null));
        if (query.Unassigned) source = source.Where(x => x.Tasks.Any()
            ? x.Tasks.Any(t => t.AssigneeAccountId == null && t.Status != ProcurementRequestStatus.Cancelled && t.Status != ProcurementRequestStatus.Completed)
                || (x.Status != ProcurementRequestStatus.Cancelled && x.Status != ProcurementRequestStatus.Completed && x.Tasks.Count() < x.Lines.Count()
                    && x.Tasks.Any(t => t.TaskGroupKey != null && t.TaskGroupKey.StartsWith(ProcurementRequest.RepairLineTaskPrefix)))
            : x.AssigneeAccountId == null);
        if (!string.IsNullOrWhiteSpace(query.AssigneeAccountCode))
        {
            var accountCode = query.AssigneeAccountCode.Trim().ToUpperInvariant();
            source = source.Where(x => db.Accounts.Any(a => a.AccountCode == accountCode
                && (a.Id == x.AssigneeAccountId || x.Tasks.Any(t => t.AssigneeAccountId == a.Id))));
        }
        if (assigneeId is not null) source = source.Where(x => x.AssigneeAccountId == assigneeId || x.Tasks.Any(t => t.AssigneeAccountId == assigneeId));
        var count = await source.CountAsync(ct);
        var items = await source.OrderByDescending(x => x.ReceivedAt).ThenBy(x => x.DisplayCode).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new ProcurementSummary(x.DisplayCode, x.Source, x.ExternalCode, x.RequestType, x.Title, x.RequestingDepartmentCode,
                x.Tasks.Any() && x.Status != ProcurementRequestStatus.Cancelled && x.Status != ProcurementRequestStatus.Completed
                ? x.Tasks.Count() < x.Lines.Count() && x.Tasks.Any(t => t.TaskGroupKey != null && t.TaskGroupKey.StartsWith(ProcurementRequest.RepairLineTaskPrefix))
                    ? ProcurementRequestStatus.InProgress
                : x.Tasks.All(t => t.Status == ProcurementRequestStatus.Cancelled) ? ProcurementRequestStatus.Cancelled
                    : x.Tasks.All(t => t.Status == ProcurementRequestStatus.Completed) ? ProcurementRequestStatus.Completed
                    : x.Tasks.Any(t => t.AssigneeAccountId != null || t.Status != ProcurementRequestStatus.Received) ? ProcurementRequestStatus.InProgress
                    : ProcurementRequestStatus.Received : x.Status, x.RequiresReview, x.SourceVersion, x.Version, x.ReceivedAt)
            { ParentRequestCode = x.ParentRequest == null ? null : x.ParentRequest.DisplayCode,
              TotalTasks = x.Tasks.Count(), AssignedTasks = x.Tasks.Count(t => t.AssigneeAccountId != null),
              CompletedTasks = x.Tasks.Count(t => t.Status == ProcurementRequestStatus.Completed),
              CancelledTasks = x.Tasks.Count(t => t.Status == ProcurementRequestStatus.Cancelled),
              AssigneeAccountCode = db.Accounts.Where(a => a.Id == x.AssigneeAccountId).Select(a => a.AccountCode).FirstOrDefault(),
              AssigneeName = (from a in db.Accounts join p in db.UserProfiles on a.UserProfileId equals p.Id where a.Id == x.AssigneeAccountId select p.FullName).FirstOrDefault() }).ToListAsync(ct);
        return new(items, count, query.Page, query.PageSize);
    }
    public async Task<IReadOnlyList<RequestAssigneeDto>> TaskAssigneesAsync(CancellationToken ct, string? departmentCode = null, Guid? assigneeId = null)
    {
        var tasks = db.Set<ProcurementRequest>().AsNoTracking().Where(t => t.ParentRequestId != null && t.AssigneeAccountId != null);
        if (departmentCode is not null) tasks = tasks.Where(t => t.RequestingDepartmentCode == departmentCode);
        if (assigneeId is not null) tasks = tasks.Where(t => t.AssigneeAccountId == assigneeId);
        return await (from account in db.Accounts.AsNoTracking()
                      join profile in db.UserProfiles.AsNoTracking() on account.UserProfileId equals profile.Id
                      where tasks.Any(t => t.AssigneeAccountId == account.Id)
                      orderby profile.FullName, account.AccountCode
                      select new RequestAssigneeDto(account.AccountCode, profile.FullName)).ToArrayAsync(ct);
    }

    public async Task<PagedResult<ProcurementEventDto>> HistoryAsync(Guid id, int page, int pageSize, CancellationToken ct, Guid[]? taskIds = null)
    {
        var ids = taskIds is null ? new[] { id } : taskIds.Append(id).ToArray();
        var source = db.Set<ProcurementRequestEvent>().AsNoTracking().Where(x => ids.Contains(x.RequestId));
        var count = await source.CountAsync(ct);
        var events = await (from e in source
                            join account in db.Accounts.AsNoTracking() on e.ActorAccountId equals account.Id
                            join scope in db.Set<ProcurementRequest>() on e.RequestId equals scope.Id
                            orderby e.OccurredAt descending, e.Id
                            select new ProcurementEventDto(e.ExternalEventId, e.SourceVersion, e.Action, e.Outcome, e.Reason, e.OccurredAt, account.AccountCode, e.Payload) { TaskCode = scope.ParentRequestId == null ? null : scope.DisplayCode })
                            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(events, count, page, pageSize);
    }
}

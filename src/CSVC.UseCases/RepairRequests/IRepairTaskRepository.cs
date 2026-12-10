using CSVC.UseCases.Common;

namespace CSVC.UseCases.RepairRequests;

public interface IRepairTaskRepository
{
    Task<PagedResult<RepairTaskRow>> ListAsync(RepairTaskQuery query, Guid viewerId, Guid? assigneeId, Guid? requestingDepartmentId, CancellationToken ct);
}

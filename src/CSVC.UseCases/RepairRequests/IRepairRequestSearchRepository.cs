using CSVC.UseCases.Common;

namespace CSVC.UseCases.RepairRequests;

public interface IRepairRequestSearchRepository
{
    Task<PagedResult<RepairRequestListRow>> SearchAsync(RepairRequestSearchQuery query, Guid? assigneeScope, Guid? departmentScope, CancellationToken ct);
}

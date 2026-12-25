using CSVC.Core.Devices;
using CSVC.UseCases.Common;

namespace CSVC.UseCases.RepairRequests;

public interface IRepairTaskRepository
{
    Task<IReadOnlyDictionary<Guid, RepairTaskDevice>> GetDevicesAsync(Guid[] deviceIds, CancellationToken ct);
    Task<PagedResult<RepairTaskRow>> ListAsync(RepairTaskQuery query, Guid viewerId, Guid? assigneeId, Guid? requestingDepartmentId, CancellationToken ct);
}

public sealed class RepairTaskDevice
{
    public Guid Id { get; init; }
    public Guid DepartmentId { get; init; }
    public required string DeviceCode { get; init; }
    public required string Name { get; init; }
    public DeviceCondition Condition { get; init; }
    public RepairTaskCreationBlock? CreationBlock { get; init; }
}

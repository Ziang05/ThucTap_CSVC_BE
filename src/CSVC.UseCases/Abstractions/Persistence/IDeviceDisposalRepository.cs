using CSVC.Core.DeviceDisposals;
using CSVC.UseCases.Common;
using CSVC.UseCases.DeviceDisposals;

namespace CSVC.UseCases.Abstractions.Persistence;

public interface IDeviceDisposalRepository
{
    Task<DeviceDisposal?> FindForUpdateAsync(string code, Guid? creatorId, CancellationToken ct);
    Task<string> GetCodeAsync(Guid disposalId, CancellationToken ct);
    Task<DeviceDisposalEvent?> FindRequestAsync(Guid requestId, CancellationToken ct);
    void Add(DeviceDisposal disposal);
    Task DeleteDraftItemsAsync(DeviceDisposal disposal, CancellationToken ct);
    Task<IReadOnlyList<DisposalDeviceSnapshot>> ReadSnapshotsAsync(IReadOnlyCollection<string> codes, CancellationToken ct);
    void AddEvent(DeviceDisposalEvent disposalEvent);

    Task<PagedResult<DisposalSummary>> ListAsync(DisposalListQuery query, Guid? creatorId, CancellationToken ct);
    Task<DisposalDetail?> DetailAsync(string code, DeviceDisposalActor actor, CancellationToken ct);
    Task<PagedResult<DisposalEvent>?> HistoryAsync(string code, DisposalPage query, Guid? creatorId, CancellationToken ct);
    Task<PagedResult<DisposalDeviceOption>> OptionsAsync(DisposalOptionsQuery query, Guid departmentId,
        DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, DisposalEligibility>> ReadEligibilityAsync(IReadOnlyCollection<Guid> deviceIds,
        Guid departmentId, Guid? ownerId, DateTimeOffset now, CancellationToken ct);
}

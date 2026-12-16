using CSVC.UseCases.Common;

namespace CSVC.UseCases.DeviceDisposals;

public interface IDeviceDisposalService
{
    Task<PagedResult<DisposalSummary>> ListAsync(DisposalListQuery query, CancellationToken ct);
    Task<DisposalDetail> DetailAsync(string code, CancellationToken ct);
    Task<PagedResult<DisposalEvent>> HistoryAsync(string code, DisposalPage query, CancellationToken ct);
    Task<PagedResult<DisposalDeviceOption>> OptionsAsync(DisposalOptionsQuery query, CancellationToken ct);
}

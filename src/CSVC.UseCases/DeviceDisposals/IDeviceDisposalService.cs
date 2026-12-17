using CSVC.UseCases.Common;

namespace CSVC.UseCases.DeviceDisposals;

public interface IDeviceDisposalService
{
    Task<DisposalDetail> CreateAsync(CreateDisposalRequest request, CancellationToken ct);
    Task SaveDraftAsync(string code, SaveDisposalDraftRequest request, CancellationToken ct);
    Task CancelAsync(string code, CancelDisposalRequest request, CancellationToken ct);
    Task SubmitAsync(string code, VersionedDisposalRequest request, CancellationToken ct);
    Task WithdrawAsync(string code, VersionedDisposalRequest request, CancellationToken ct);
    Task ReturnAsync(string code, ReviewDisposalRequest request, CancellationToken ct);
    Task ApproveAsync(string code, ApproveDisposalRequest request, CancellationToken ct);
    Task RejectAsync(string code, ReviewDisposalRequest request, CancellationToken ct);
    Task RecordResultsAsync(string code, RecordDisposalResultsRequest request, CancellationToken ct);
    Task<PagedResult<DisposalSummary>> ListAsync(DisposalListQuery query, CancellationToken ct);
    Task<DisposalDetail> DetailAsync(string code, CancellationToken ct);
    Task<PagedResult<DisposalEvent>> HistoryAsync(string code, DisposalPage query, CancellationToken ct);
    Task<PagedResult<DisposalDeviceOption>> OptionsAsync(DisposalOptionsQuery query, CancellationToken ct);
}

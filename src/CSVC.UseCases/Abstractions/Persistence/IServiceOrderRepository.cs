using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Common;
using CSVC.UseCases.ServiceOrders.DTOs;

namespace CSVC.UseCases.Abstractions.Persistence;

public interface IServiceOrderRepository : IRepository<ServiceOrder>
{
    Task<ServiceOrder?> GetAggregateAsync(string code, bool tracked, CancellationToken ct);
    Task<IReadOnlyList<ServiceOrder>> GetAggregatesByIdsAsync(Guid[] ids, CancellationToken ct);
    Task<HashSet<Guid>> FindHeldDeviceIdsAsync(Guid orderId, CancellationToken ct);
    void RemoveDraftItems(ServiceOrder order);
    Task<ServiceOrder?> GetByCreateRequestAsync(Guid requestId, CancellationToken ct);
    Task<ServiceOrder?> GetByExportCodeAsync(string code, bool tracked, CancellationToken ct);
    Task<PagedResult<ServiceOrder>> ListAsync(ServiceOrderListQuery query, Guid viewerId, Guid? repairViewer, CancellationToken ct);
    Task<PagedResult<ExportSlip>> ListExportsAsync(ExportSlipListQuery query, Guid? repairViewer, CancellationToken ct);
    Task<PagedResult<ServiceHistoryDto>> HistoryAsync(Guid orderId, ServiceHistoryQuery query, Guid[]? visibleItemIds, CancellationToken ct);
    Task<PagedResult<ServiceHistoryDto>> ExportHistoryAsync(Guid slipId, ServiceHistoryQuery query, Guid[]? visibleItemIds, CancellationToken ct);
    Task<IReadOnlyList<ServiceOrder>> GetByExportIdsAsync(IEnumerable<Guid> ids, CancellationToken ct);
    Task<int> NextReturnSequenceAsync(Guid exportId, CancellationToken ct);
    Task<ExportReturnSlip?> GetReturnAsync(string code, CancellationToken ct);
    Task<ExportReturnSlip?> GetReturnByRequestAsync(Guid requestId, CancellationToken ct);
    Task<PagedResult<ExportReturnSlip>> ListReturnsAsync(ExportReturnListQuery query, Guid? repairViewer, CancellationToken ct);
    Task<PagedResult<ServiceHistoryDto>> ReturnHistoryAsync(Guid returnId, ServiceHistoryQuery query, Guid[]? visibleItemIds, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, string>> AccountCodesAsync(IEnumerable<Guid> ids, CancellationToken ct);
}

using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Common;
using CSVC.UseCases.ServiceOrders.DTOs;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed class ServiceOrderRepository(CsvcDbContext context) : GenericRepository<ServiceOrder>(context), IServiceOrderRepository
{
    private IQueryable<ServiceOrder> Aggregate(bool tracked)
    {
        var query = _context.ServiceOrders.Include(x => x.SourceRequest).Include(x => x.Items).ThenInclude(x => x.RepairDetail)!.ThenInclude(x => x!.DamageReport)
            .Include(x => x.Items).ThenInclude(x => x.MaintenancePeriod)
            .Include(x => x.Items).ThenInclude(x => x.DamageSession)!.ThenInclude(x => x!.RepairAssignees)
            .Include(x => x.RepairRequestAttempts)
            .Include(x => x.ExportSlips).ThenInclude(x => x.Facility)
            .Include(x => x.ExportSlips).ThenInclude(x => x.Items).ThenInclude(x => x.ReturnItem)!.ThenInclude(x => x!.ReturnSlip).AsSplitQuery();
        return tracked ? query : query.AsNoTracking();
    }

    public Task<ServiceOrder?> GetAggregateAsync(string code, bool tracked, CancellationToken ct)
        => Aggregate(tracked).SingleOrDefaultAsync(x => x.DisplayCode == code, ct);
    public async Task<IReadOnlyList<ServiceOrder>> GetAggregatesByIdsAsync(Guid[] ids, CancellationToken ct)
        => await Aggregate(false).Where(x => ids.Contains(x.Id)).ToListAsync(ct);

    public Task<HashSet<Guid>> FindHeldDeviceIdsAsync(Guid orderId, CancellationToken ct)
        => (from item in _context.ServiceOrderItems
            join order in _context.ServiceOrders on item.ServiceOrderId equals order.Id
            where order.Id == orderId
                && (order.Status == ServiceWorkflowStatus.Created || order.Status == ServiceWorkflowStatus.PendingApproval)
                && (_context.DeviceOperationHolds.Any(hold => hold.DeviceId == item.DeviceId)
                    || _context.Set<ServiceOrderDeviceHold>().Any(hold => hold.DeviceId == item.DeviceId)
                    || _context.Set<ExportDeviceGuard>().Any(guard => guard.DeviceId == item.DeviceId))
            select item.DeviceId).ToHashSetAsync(ct);

    public void RemoveDraftItems(ServiceOrder order)
    {
        var items = order.Items.ToArray();
        _context.Set<RepairItemDetail>().RemoveRange(items.Select(item => item.RepairDetail).OfType<RepairItemDetail>());
        _context.ServiceOrderItems.RemoveRange(items);
        order.Items.Clear();
    }

    public Task<ServiceOrder?> GetByCreateRequestAsync(Guid requestId, CancellationToken ct)
        => Aggregate(false).SingleOrDefaultAsync(x => x.CreateRequestId == requestId, ct);
    public Task<ServiceOrder?> GetByExportCodeAsync(string code, bool tracked, CancellationToken ct)
        => Aggregate(tracked).SingleOrDefaultAsync(x => x.ExportSlips.Any(e => e.DisplayCode == code), ct);

    private IQueryable<Guid> VisibleItemIds(Guid? repairViewer)
        => _context.ServiceOrderItems.Where(item => repairViewer == null
            || !_context.Set<CSVC.Core.RepairRequests.RepairRequestAttempt>().Any(attempt => attempt.OrderId == item.ServiceOrderId)
            || _context.Set<CSVC.Core.RepairRequests.RepairRequestAttempt>().Any(attempt =>
                attempt.OrderId == item.ServiceOrderId && attempt.DamageSessionId == item.DamageSessionId
                && item.DamageSession!.RepairAssignees.Any(member => member.AccountId == repairViewer)))
            .Select(item => item.Id);

    public async Task<PagedResult<ServiceOrder>> ListAsync(ServiceOrderListQuery query, Guid viewerId, Guid? repairViewer, CancellationToken ct)
    {
        var visibleItemIds = VisibleItemIds(repairViewer);
        var source = Aggregate(false).Where(x => !x.IsPrivate || x.CreatedByAccountId == viewerId || x.RepairRequestAttempts.Any());
        if (repairViewer.HasValue) source = source.Where(x => x.Items.Any(i => visibleItemIds.Contains(i.Id)));
        if (query.OrderType is { } type) source = source.Where(x => x.OrderType == type);
        if (query.Status is { } status) source = source.Where(x => x.Status == status);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim().ToUpperInvariant();
            source = source.Where(x => x.DisplayCode.Contains(search));
        }
        if (query.CreatedByAccountCode?.Trim().ToUpperInvariant() is { Length: > 0 } creator)
            source = source.Where(x => _context.Accounts.Any(a => a.Id == x.CreatedByAccountId && a.AccountCode == creator));
        if (query.CreatedFrom?.ToUniversalTime() is { } createdFrom) source = source.Where(x => x.CreatedAt >= createdFrom);
        if (query.CreatedTo?.ToUniversalTime() is { } createdTo) source = source.Where(x => x.CreatedAt <= createdTo);

        var deviceCode = FilterCode(query.DeviceCode);
        var damageReportCode = FilterCode(query.DamageReportCode);
        var executionMethod = query.ExecutionMethod;
        var itemStatus = query.ItemStatus;
        if (deviceCode is not null || damageReportCode is not null || executionMethod is not null || itemStatus is not null)
            source = source.Where(x => x.Items.Any(i =>
                visibleItemIds.Contains(i.Id)
                && (deviceCode == null || i.DeviceCodeSnapshot == deviceCode)
                && (executionMethod == null || i.ExecutionMethod == executionMethod)
                && (itemStatus == null || i.ExecutionStatus == itemStatus)
                && (damageReportCode == null || i.RepairDetail != null && i.RepairDetail.DamageReport != null
                    && i.RepairDetail.DamageReport.ReportCode == damageReportCode)));
        var total = await source.CountAsync(ct);
        var items = await source.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.DisplayCode)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<PagedResult<ExportSlip>> ListExportsAsync(ExportSlipListQuery query, Guid? repairViewer, CancellationToken ct)
    {
        var visibleItemIds = VisibleItemIds(repairViewer);
        var source = _context.ExportSlips.AsNoTracking().AsQueryable();
        if (repairViewer.HasValue) source = source.Where(x => x.Items.Any(i => visibleItemIds.Contains(i.ServiceOrderItemId)));
        if (query.Status is { } status) source = source.Where(x => x.Status == status);
        if (!string.IsNullOrWhiteSpace(query.ServiceOrderCode))
        {
            var code = query.ServiceOrderCode.Trim().ToUpperInvariant();
            source = source.Where(x => _context.ServiceOrders.Any(o => o.Id == x.ServiceOrderId && o.DisplayCode == code));
        }
        if (FilterCode(query.Search) is { } codeSearch) source = source.Where(x => x.DisplayCode.Contains(codeSearch));
        if (query.OrderType is { } type)
            source = source.Where(x => _context.ServiceOrders.Any(o => o.Id == x.ServiceOrderId && o.OrderType == type));
        if (query.Facility?.Trim() is { Length: > 0 } facility)
        {
            var name = facility.ToLowerInvariant();
            var code = facility.ToUpperInvariant();
            source = source.Where(x => x.FacilityNameSnapshot.ToLower().Contains(name)
                || x.Facility != null && x.Facility.DisplayCode == code);
        }
        if (query.PlannedFrom?.ToUniversalTime() is { } plannedFrom) source = source.Where(x => x.PlannedExportAt >= plannedFrom);
        if (query.PlannedTo?.ToUniversalTime() is { } plannedTo) source = source.Where(x => x.PlannedExportAt <= plannedTo);
        if (query.CreatedFrom?.ToUniversalTime() is { } createdFrom) source = source.Where(x => x.CreatedAt >= createdFrom);
        if (query.CreatedTo?.ToUniversalTime() is { } createdTo) source = source.Where(x => x.CreatedAt <= createdTo);
        var deviceCode = FilterCode(query.DeviceCode);
        var itemResult = query.ItemResult;
        if (deviceCode is not null || itemResult is not null)
            source = source.Where(x => x.Items.Any(i =>
                visibleItemIds.Contains(i.ServiceOrderItemId)
                && (deviceCode == null || i.DeviceCodeSnapshot == deviceCode)
                && (itemResult == null || i.Result == itemResult)));
        var total = await source.CountAsync(ct);
        var items = await source.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.DisplayCode)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    private static string? FilterCode(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    public async Task<IReadOnlyList<ServiceOrder>> GetByExportIdsAsync(IEnumerable<Guid> ids, CancellationToken ct)
        => await Aggregate(false).Where(o => o.ExportSlips.Any(e => ids.Contains(e.Id))).ToListAsync(ct);
    public async Task<int> NextReturnSequenceAsync(Guid exportId, CancellationToken ct)
        => (await _context.Set<ExportReturnSlip>().Where(r => r.ExportSlipId == exportId).Select(r => (int?)r.SequenceNo).MaxAsync(ct) ?? 0) + 1;
    public Task<ExportReturnSlip?> GetReturnAsync(string code, CancellationToken ct)
        => _context.Set<ExportReturnSlip>().AsNoTracking().Include(x => x.Items).SingleOrDefaultAsync(x => x.DisplayCode == code, ct);
    public Task<ExportReturnSlip?> GetReturnByRequestAsync(Guid requestId, CancellationToken ct)
        => _context.Set<ExportReturnSlip>().AsNoTracking().Include(x => x.Items).SingleOrDefaultAsync(x => x.CreateRequestId == requestId, ct);
    public async Task<PagedResult<ExportReturnSlip>> ListReturnsAsync(ExportReturnListQuery query, Guid? repairViewer, CancellationToken ct)
    {
        var source = _context.Set<ExportReturnSlip>().AsNoTracking().Include(x => x.Items).AsQueryable();
        if (repairViewer.HasValue)
        {
            var visibleItems = VisibleItemIds(repairViewer);
            source = source.Where(x => x.Items.Any(i => _context.ExportSlipItems.Any(e =>
                e.Id == i.ExportSlipItemId && visibleItems.Contains(e.ServiceOrderItemId))));
        }
        if (!string.IsNullOrWhiteSpace(query.ExportSlipCode))
        {
            var code = query.ExportSlipCode.Trim().ToUpperInvariant();
            source = source.Where(x => _context.ExportSlips.Any(e => e.Id == x.ExportSlipId && e.DisplayCode == code));
        }
        var total = await source.CountAsync(ct);
        var items = await source.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.DisplayCode)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }
    public async Task<PagedResult<ServiceHistoryDto>> ReturnHistoryAsync(Guid returnId, ServiceHistoryQuery query, Guid[]? visibleItemIds, CancellationToken ct)
    {
        var source = _context.Set<ExportReturnHistory>().AsNoTracking().Where(x => x.ReturnSlipId == returnId);
        if (visibleItemIds is not null)
            source = source.Where(x => _context.Set<ExportReturnSlipItem>().Any(ri => ri.Id == x.ReturnSlipItemId
                && _context.ExportSlipItems.Any(ei => ei.Id == ri.ExportSlipItemId && visibleItemIds.Contains(ei.ServiceOrderItemId))));
        var total = await source.CountAsync(ct);
        var items = await source.OrderBy(x => x.OccurredAt).ThenBy(x => x.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new ServiceHistoryDto(x.ActionCode, x.Outcome.ToString(), x.OccurredAt,
                _context.Accounts.Where(a => a.Id == x.ActorAccountId).Select(a => a.AccountCode).FirstOrDefault(),
                (from ri in _context.Set<ExportReturnSlipItem>()
                 join ei in _context.ExportSlipItems on ri.ExportSlipItemId equals ei.Id
                 join si in _context.ServiceOrderItems on ei.ServiceOrderItemId equals si.Id
                 where ri.Id == x.ReturnSlipItemId
                 select (int?)si.ItemNo).FirstOrDefault(),
                null, null, x.BeforeData, x.AfterData)).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<PagedResult<ServiceHistoryDto>> HistoryAsync(Guid orderId, ServiceHistoryQuery query, Guid[]? visibleItemIds, CancellationToken ct)
    {
        var source = _context.ServiceOrderHistories.AsNoTracking().Where(x => x.ServiceOrderId == orderId);
        if (visibleItemIds is not null)
            source = source.Where(x => x.ServiceOrderItemId.HasValue && visibleItemIds.Contains(x.ServiceOrderItemId.Value));
        var total = await source.CountAsync(ct);
        var items = await source.OrderBy(x => x.OccurredAt).ThenBy(x => x.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new ServiceHistoryDto(x.ActionCode, x.Outcome.ToString(), x.OccurredAt,
                _context.Accounts.Where(a => a.Id == x.ActorAccountId).Select(a => a.AccountCode).FirstOrDefault(),
                _context.ServiceOrderItems.Where(i => i.Id == x.ServiceOrderItemId).Select(i => (int?)i.ItemNo).FirstOrDefault(),
                _context.ExportSlips.Where(e => e.Id == x.RelatedExportSlipId).Select(e => e.DisplayCode).FirstOrDefault(),
                x.ReasonCode, x.BeforeData, x.AfterData)).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<PagedResult<ServiceHistoryDto>> ExportHistoryAsync(Guid slipId, ServiceHistoryQuery query, Guid[]? visibleItemIds, CancellationToken ct)
    {
        var source = _context.ExportHistories.AsNoTracking().Where(x => x.ExportSlipId == slipId);
        if (visibleItemIds is not null)
            source = source.Where(x => _context.ExportSlipItems.Any(i => i.Id == x.ExportSlipItemId
                && visibleItemIds.Contains(i.ServiceOrderItemId)));
        var total = await source.CountAsync(ct);
        var items = await source.OrderBy(x => x.OccurredAt).ThenBy(x => x.Id)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new ServiceHistoryDto(x.ActionCode, x.Outcome.ToString(), x.OccurredAt,
                _context.Accounts.Where(a => a.Id == x.ActorAccountId).Select(a => a.AccountCode).FirstOrDefault(),
                (from ei in _context.ExportSlipItems
                 join si in _context.ServiceOrderItems on ei.ServiceOrderItemId equals si.Id
                 where ei.Id == x.ExportSlipItemId
                 select (int?)si.ItemNo).FirstOrDefault(),
                null, x.ReasonCode, x.BeforeData, x.AfterData)).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> AccountCodesAsync(IEnumerable<Guid> ids, CancellationToken ct)
        => await _context.Accounts.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.AccountCode, ct);
}

using CSVC.Core.Common;
using CSVC.Core.Devices;
using CSVC.Core.ProcurementRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Common;
using CSVC.UseCases.ProcurementRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed partial class ProcurementRequestRepository
{
    public async Task<PagedResult<ProcurementTaskLineKey>> TaskLineKeysAsync(ProcurementTaskLineQuery query, CancellationToken ct,
        string? departmentCode = null, Guid? assigneeId = null)
    {
        var tasks = QuerySource(query, departmentCode, assigneeId).Where(t => t.RequestType == ProcurementRequestType.Purchase);
        if (!string.IsNullOrWhiteSpace(query.TaskSearch))
        {
            var term = query.TaskSearch.Trim().ToLowerInvariant();
            tasks = tasks.Where(t => t.Title.ToLower().Contains(term) || t.DisplayCode.ToLower().Contains(term));
        }
        if (!string.IsNullOrWhiteSpace(query.RequestSearch))
        {
            var term = query.RequestSearch.Trim().ToLowerInvariant();
            tasks = tasks.Where(t => t.ParentRequest != null && (t.ParentRequest.Title.ToLower().Contains(term)
                || t.ParentRequest.DisplayCode.ToLower().Contains(term) || t.ParentRequest.ExternalCode.ToLower().Contains(term)));
        }
        var rows = from task in tasks from line in task.Lines
            where line.Kind == ProcurementLineKind.Equipment || line.Kind == ProcurementLineKind.Material
            select new { Task = task, Line = line };
        if (query.LineKind is { } kind) rows = rows.Where(x => x.Line.Kind == kind);
        if (!string.IsNullOrWhiteSpace(query.ItemSearch))
        {
            var term = query.ItemSearch.Trim().ToLowerInvariant();
            rows = rows.Where(x => x.Line.Description.ToLower().Contains(term)
                || (x.Line.CategoryCode != null && x.Line.CategoryCode.ToLower().Contains(term))
                || db.DeviceCategories.Any(c => c.DisplayCode == x.Line.CategoryCode && c.Name.ToLower().Contains(term))
                || db.Set<CSVC.Core.Materials.MaterialItem>().Any(m => m.Code == x.Line.CategoryCode && m.Name.ToLower().Contains(term)));
        }
        var count = await rows.CountAsync(ct);
        var items = await rows.OrderByDescending(x => x.Task.ReceivedAt).ThenBy(x => x.Task.DisplayCode).ThenBy(x => x.Line.SourceLineCode)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(x => new ProcurementTaskLineKey(x.Task.DisplayCode, x.Line.SourceLineCode)).ToArrayAsync(ct);
        return new(items, count, query.Page, query.PageSize);
    }
}

public sealed partial class DeviceRepository
{
    public async Task<PagedResult<ProcurementDeviceOption>> ProcurementOptionsAsync(Guid departmentId, Guid requestId,
        IReadOnlyList<string> selectedCodes, IReadOnlyList<string> excludedCodes, string categoryCode, ProcurementDeviceQuery query, CancellationToken ct)
    {
        var source = from device in _context.Devices.AsNoTracking()
            join category in _context.DeviceCategories on device.CategoryId equals category.Id
            where device.DepartmentId == departmentId && device.UseState == DeviceUseState.InStorage && device.Quantity == 1
                && !excludedCodes.Contains(device.DeviceCode)
                && device.Condition == DeviceCondition.Good && category.DisplayCode == categoryCode && category.Status == EntityStatus.Active
                && !_context.Set<ServiceOrderDeviceHold>().Any(h => h.DeviceId == device.Id)
                && !_context.DeviceOperationHolds.Any(h => h.DeviceId == device.Id
                    && !(h.OperationKind == DeviceOperationKind.Procurement && h.OperationId == requestId && selectedCodes.Contains(device.DeviceCode)))
            select new { device.DeviceCode, device.Name, device.SerialNumber, CategoryCode = category.DisplayCode, Selected = selectedCodes.Contains(device.DeviceCode) };
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLowerInvariant();
            source = source.Where(d => d.DeviceCode.ToLower().Contains(term) || d.Name.ToLower().Contains(term)
                || (d.SerialNumber != null && d.SerialNumber.ToLower().Contains(term)));
        }
        var count = await source.CountAsync(ct);
        return new(await source.OrderByDescending(d => d.Selected).ThenBy(d => d.Name).ThenBy(d => d.DeviceCode)
            .Skip((query.Page - 1) * query.PageSize).Take(query.PageSize)
            .Select(d => new ProcurementDeviceOption(d.DeviceCode, d.Name, d.SerialNumber, d.CategoryCode, d.Selected)).ToArrayAsync(ct), count, query.Page, query.PageSize);
    }
}

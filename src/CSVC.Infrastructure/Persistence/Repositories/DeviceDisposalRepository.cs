using System.Data;
using System.Text.Json;
using CSVC.Core.DamageReports;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Accounts.DTOs;
using CSVC.UseCases.Common;
using CSVC.UseCases.DeviceDisposals;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed class DeviceDisposalRepository(CsvcDbContext db, TimeProvider clock) : IDeviceDisposalRepository
{
    public Task<DeviceDisposal?> FindForUpdateAsync(string code, Guid? creatorId, CancellationToken ct) =>
        Scoped(creatorId).Include(x => x.Items).SingleOrDefaultAsync(x => x.DisposalCode == code, ct);

    public Task<string> GetCodeAsync(Guid disposalId, CancellationToken ct) =>
        db.DeviceDisposals.Where(x => x.Id == disposalId).Select(x => x.DisposalCode).SingleAsync(ct);

    public Task<DeviceDisposalEvent?> FindRequestAsync(Guid requestId, CancellationToken ct) =>
        db.DeviceDisposalEvents.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, ct);

    public void Add(DeviceDisposal disposal) => db.DeviceDisposals.Add(disposal);

    public async Task DeleteDraftItemsAsync(DeviceDisposal disposal, CancellationToken ct)
    {
        if (disposal.Items.Count == 0) return;
        db.DeviceDisposalItems.RemoveRange(disposal.Items.ToArray());
        // Commit is owned by IInventoryTransaction. Flush deletes before staging replacement rows.
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<DisposalDeviceSnapshot>> ReadSnapshotsAsync(
        IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        if (codes.Count == 0) return [];
        return await (from device in db.Devices
            where codes.Contains(device.DeviceCode)
            join department in db.Departments on device.DepartmentId equals department.Id
            join zone in db.Areas on device.AreaId equals (Guid?)zone.Id into areas
            from area in areas.DefaultIfEmpty()
            select new DisposalDeviceSnapshot(device.Id, device.DeviceCode, device.Name, device.DepartmentId,
                department.Code, device.AreaId, area == null ? null : area.Code, device.Condition)).ToListAsync(ct);
    }

    public Task<Dictionary<Guid, Device>> LoadDevicesTrackedAsync(Guid[] deviceIds, CancellationToken ct) =>
        db.Devices.Where(device => deviceIds.Contains(device.Id)).ToDictionaryAsync(device => device.Id, ct);

    public Task<Dictionary<Guid, DeviceDamageSession>> LoadOpenDamageSessionsTrackedAsync(Guid[] deviceIds, CancellationToken ct) =>
        db.Set<DeviceDamageSession>().Where(session => deviceIds.Contains(session.DeviceId) && session.ClosedAt == null)
            .ToDictionaryAsync(session => session.DeviceId, ct);

    public void AddEvent(DeviceDisposalEvent disposalEvent) => db.DeviceDisposalEvents.Add(disposalEvent);

    private IQueryable<DeviceDisposal> Scoped(Guid? creatorId) =>
        db.DeviceDisposals.Where(x => creatorId == null || x.CreatedByAccountId == creatorId);

    private IQueryable<DisposalSummary> Summaries(IQueryable<DeviceDisposal> source) =>
        from disposal in source
        join account in db.Accounts on disposal.CreatedByAccountId equals account.Id
        join profile in db.UserProfiles on account.UserProfileId equals profile.Id
        select new DisposalSummary(disposal.DisposalCode, disposal.Status, disposal.Version, disposal.Reason,
            account.AccountCode, profile.FullName, disposal.CreatedAt, disposal.UpdatedAt, disposal.SubmittedAt,
            disposal.ApprovedAt, disposal.CompletedAt, disposal.Items.Count,
            disposal.Items.Count(x => x.ResultStatus == DeviceDisposalResultStatus.Pending),
            disposal.Items.Count(x => x.ResultStatus == DeviceDisposalResultStatus.Disposed),
            disposal.Items.Count(x => x.ResultStatus == DeviceDisposalResultStatus.NotPerformed));

    public async Task<PagedResult<DisposalSummary>> ListAsync(DisposalListQuery query, Guid? creatorId, CancellationToken ct)
    {
        var source = Scoped(creatorId);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = SearchPattern(query.Search);
            source = source.Where(x => EF.Functions.ILike(x.DisposalCode, pattern, "\\")
                || x.Items.Any(i => EF.Functions.ILike(i.DeviceCodeSnapshot, pattern, "\\")
                    || EF.Functions.ILike(i.DeviceNameSnapshot, pattern, "\\")));
        }
        if (query.Status is { } status) source = source.Where(x => x.Status == status);
        if (!string.IsNullOrWhiteSpace(query.CreatedByAccountCode))
        {
            var code = query.CreatedByAccountCode.Trim().ToLowerInvariant();
            source = source.Where(x => db.Accounts.Any(a => a.Id == x.CreatedByAccountId
                && EF.Property<string>(a, "NormalizedCode") == code));
        }
        if (query.FromDate is { } from)
        {
            var utc = from.ToUniversalTime();
            source = source.Where(x => x.CreatedAt >= utc);
        }
        if (query.ToDate is { } to)
        {
            var utc = to.ToUniversalTime();
            source = source.Where(x => x.CreatedAt < utc);
        }
        var total = await source.CountAsync(ct);
        var ordered = (query.SortBy, query.SortDirection) switch
        {
            (DisposalSortBy.DisposalCode, SortDirection.Asc) => source.OrderBy(x => x.DisposalCode),
            (DisposalSortBy.DisposalCode, _) => source.OrderByDescending(x => x.DisposalCode),
            (DisposalSortBy.UpdatedAt, SortDirection.Asc) => source.OrderBy(x => x.UpdatedAt).ThenBy(x => x.DisposalCode),
            (DisposalSortBy.UpdatedAt, _) => source.OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.DisposalCode),
            (_, SortDirection.Asc) => source.OrderBy(x => x.CreatedAt).ThenBy(x => x.DisposalCode),
            _ => source.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.DisposalCode)
        };
        var items = await Summaries(ordered.Skip(Offset(query)).Take(query.PageSize)).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<DisposalDetail?> DetailAsync(string code, DeviceDisposalActor actor, CancellationToken ct)
    {
        await using var snapshot = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var source = Scoped(actor.CreatorScope).Where(x => x.DisposalCode == code);
        var header = await (
            from disposal in source
            join creator in db.Accounts on disposal.CreatedByAccountId equals creator.Id
            join creatorProfile in db.UserProfiles on creator.UserProfileId equals creatorProfile.Id
            join approvedAccount in db.Accounts on disposal.ApprovedByAccountId equals (Guid?)approvedAccount.Id into approval
            from approver in approval.DefaultIfEmpty()
            join approvedProfile in db.UserProfiles on approver.UserProfileId equals approvedProfile.Id into approvalProfiles
            from approverProfile in approvalProfiles.DefaultIfEmpty()
            select new
            {
                disposal.Id, disposal.DisposalCode, disposal.Status, disposal.Version, disposal.Reason, disposal.Notes,
                disposal.CreatedByAccountId, CreatedByAccountCode = creator.AccountCode, CreatedByFullName = creatorProfile.FullName,
                disposal.CreatedAt, disposal.UpdatedAt, disposal.SubmittedAt, disposal.ApprovedAt, disposal.CompletedAt,
                disposal.SubmissionNo, disposal.DecisionReference, ApprovedByAccountCode = (string?)approver.AccountCode,
                ApprovedByFullName = (string?)approverProfile.FullName,
                LatestReview = (from entry in db.DeviceDisposalEvents
                    join actorAccount in db.Accounts on entry.ActorAccountId equals actorAccount.Id
                    join actorProfile in db.UserProfiles on actorAccount.UserProfileId equals actorProfile.Id
                    where entry.DisposalId == disposal.Id
                        && (entry.Action == DeviceDisposalEventAction.Returned || entry.Action == DeviceDisposalEventAction.Rejected)
                    orderby entry.VersionAfter descending
                    select new DisposalLatestReview(entry.Action, entry.Reason!, actorAccount.AccountCode, actorProfile.FullName,
                        entry.OccurredAt, entry.SubmissionNo)).FirstOrDefault()
            }).SingleOrDefaultAsync(ct);
        if (header is null) return null;

        var rows = await (
            from item in db.DeviceDisposalItems.AsNoTracking()
            where item.DisposalId == header.Id
            join actorAccount in db.Accounts on item.RecordedByAccountId equals (Guid?)actorAccount.Id into accounts
            from recorder in accounts.DefaultIfEmpty()
            orderby item.LineNo
            select new { Item = item, Code = (string?)recorder.AccountCode }).ToListAsync(ct);
        IReadOnlyDictionary<Guid, DisposalEligibility>? eligibility = null;
        if (header.Status is DeviceDisposalStatus.Draft or DeviceDisposalStatus.PendingApproval)
            eligibility = await ReadEligibilityAsync(rows.Select(x => x.Item.DeviceId).ToArray(), actor.EquipmentDepartmentId,
                header.Status == DeviceDisposalStatus.PendingApproval ? header.Id : null, clock.GetUtcNow(), ct);
        var items = rows.Select(row =>
        {
            var item = row.Item;
            var eligibilityCode = eligibility?.GetValueOrDefault(item.DeviceId)?.ForItem(item, header.Status == DeviceDisposalStatus.PendingApproval);
            return new DisposalItem(item.LineNo, item.DeviceCodeSnapshot, item.DeviceNameSnapshot, item.DepartmentCodeSnapshot,
                item.AreaCodeSnapshot, item.ConditionSnapshot, item.ResultStatus, item.RecordedAt, row.Code, item.PerformedAt,
                item.EvidenceReference, item.ResultReason, item.ResultNotes, eligibilityCode);
        }).ToArray();
        return new(header.DisposalCode, header.Status, header.Version, header.Reason, header.CreatedByAccountCode,
            header.CreatedByFullName, header.CreatedAt, header.UpdatedAt, header.SubmittedAt, header.ApprovedAt, header.CompletedAt,
            items.Length, items.Count(x => x.ResultStatus == DeviceDisposalResultStatus.Pending),
            items.Count(x => x.ResultStatus == DeviceDisposalResultStatus.Disposed),
            items.Count(x => x.ResultStatus == DeviceDisposalResultStatus.NotPerformed), header.Notes, header.SubmissionNo,
            header.DecisionReference, header.ApprovedByAccountCode, header.ApprovedByFullName,
            header.LatestReview, actor.AllowedActions(header.Status, header.CreatedByAccountId), items);
    }

    public async Task<PagedResult<DisposalEvent>?> HistoryAsync(string code, DisposalPage query, Guid? creatorId, CancellationToken ct)
    {
        var id = await Scoped(creatorId).Where(x => x.DisposalCode == code).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (id is null) return null;
        var source = db.DeviceDisposalEvents.Where(x => x.DisposalId == id);
        var total = await source.CountAsync(ct);
        var rows = await (
            from entry in source
            join account in db.Accounts on entry.ActorAccountId equals account.Id
            join profile in db.UserProfiles on account.UserProfileId equals profile.Id
            orderby entry.VersionAfter descending
            select new
            {
                entry.Action, entry.FromStatus, entry.ToStatus, entry.VersionAfter, entry.SubmissionNo, account.AccountCode,
                profile.FullName, entry.OccurredAt, entry.Reason, entry.BeforeData, entry.AfterData
            }).Skip(Offset(query)).Take(query.PageSize).ToListAsync(ct);
        var items = rows.Select(x => new DisposalEvent(x.Action, x.FromStatus, x.ToStatus, x.VersionAfter, x.SubmissionNo,
            x.AccountCode, x.FullName, x.OccurredAt, x.Reason,
            x.BeforeData is null ? null : JsonSerializer.Deserialize<JsonElement>(x.BeforeData),
            JsonSerializer.Deserialize<JsonElement>(x.AfterData))).ToArray();
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<PagedResult<DisposalDeviceOption>> OptionsAsync(DisposalOptionsQuery query, Guid departmentId,
        DateTimeOffset now, CancellationToken ct)
    {
        var devices = db.Devices.AsQueryable();
        if (query.Condition is { } condition)
            devices = devices.Where(x => x.Condition == condition);
        if (!string.IsNullOrWhiteSpace(query.CategoryCode))
        {
            var code = query.CategoryCode.Trim().ToUpperInvariant();
            devices = devices.Where(x => db.DeviceCategories.Any(category => category.Id == x.CategoryId && category.DisplayCode == code));
        }
        if (!string.IsNullOrWhiteSpace(query.AreaCode))
        {
            var code = query.AreaCode.Trim().ToUpperInvariant();
            devices = devices.Where(x => db.Areas.Any(area => area.Id == x.AreaId && area.Code == code));
        }
        if (!string.IsNullOrWhiteSpace(query.DepartmentCode))
        {
            var code = query.DepartmentCode.Trim().ToUpperInvariant();
            devices = devices.Where(x => db.Departments.Any(department => department.Id == x.DepartmentId && department.Code == code));
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = SearchPattern(query.Search);
            devices = devices.Where(x => EF.Functions.ILike(x.DeviceCode, pattern, "\\")
                || EF.Functions.ILike(x.Name, pattern, "\\") || EF.Functions.ILike(x.Barcode, pattern, "\\")
                || x.SerialNumber != null && EF.Functions.ILike(x.SerialNumber, pattern, "\\"));
        }
        var options = Eligibility(devices, departmentId, null, now);
        if (query.Selectable is { } selectable)
            options = options.Where(x => (x.BlockReason == null) == selectable);
        var total = await options.CountAsync(ct);
        var candidates = from option in options
            join device in db.Devices on option.DeviceId equals device.Id
            join department in db.Departments on device.DepartmentId equals department.Id
            join category in db.DeviceCategories on device.CategoryId equals category.Id
            join areaRow in db.Areas on device.AreaId equals (Guid?)areaRow.Id into areas
            from area in areas.DefaultIfEmpty()
            select new { device.DeviceCode, device.Name, device.Barcode, device.SerialNumber, DepartmentCode = department.Code,
                AreaCode = area == null ? null : area.Code, device.Condition, CategoryName = category.Name, option.BlockReason };
        var descending = query.SortDirection == SortDirection.Desc;
        var ordered = query.SortBy switch
        {
            DisposalDeviceSortBy.Name => descending ? candidates.OrderByDescending(x => x.Name) : candidates.OrderBy(x => x.Name),
            DisposalDeviceSortBy.Category => descending ? candidates.OrderByDescending(x => x.CategoryName) : candidates.OrderBy(x => x.CategoryName),
            DisposalDeviceSortBy.Area => descending ? candidates.OrderByDescending(x => x.AreaCode) : candidates.OrderBy(x => x.AreaCode),
            DisposalDeviceSortBy.Condition => descending ? candidates.OrderByDescending(x => x.Condition) : candidates.OrderBy(x => x.Condition),
            DisposalDeviceSortBy.Selectable => descending ? candidates.OrderByDescending(x => x.BlockReason != null) : candidates.OrderBy(x => x.BlockReason != null),
            _ => descending ? candidates.OrderByDescending(x => x.DeviceCode) : candidates.OrderBy(x => x.DeviceCode),
        };
        var items = await ordered.ThenBy(x => x.DeviceCode).Skip(Offset(query)).Take(query.PageSize)
            .Select(x => new DisposalDeviceOption(x.DeviceCode, x.Name, x.Barcode, x.SerialNumber, x.DepartmentCode,
                x.AreaCode, x.Condition, x.CategoryName, x.BlockReason)).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<IReadOnlyDictionary<Guid, DisposalEligibility>> ReadEligibilityAsync(IReadOnlyCollection<Guid> deviceIds,
        Guid departmentId, Guid? ownerId, DateTimeOffset now, CancellationToken ct)
    {
        if (deviceIds.Count == 0) return new Dictionary<Guid, DisposalEligibility>();
        var source = db.Devices.Where(x => deviceIds.Contains(x.Id));
        return await Eligibility(source, departmentId, ownerId, now).ToDictionaryAsync(x => x.DeviceId, ct);
    }

    private IQueryable<DisposalEligibility> Eligibility(IQueryable<Device> source, Guid departmentId, Guid? ownerId, DateTimeOffset now)
    {
        var facts = source.Select(device => new DisposalEligibilityFacts
        {
            DeviceId = device.Id,
            DeviceCode = device.DeviceCode,
            DisposedAt = device.DisposedAt,
            Quantity = device.Quantity,
            Condition = device.Condition,
            DepartmentId = device.DepartmentId,
            AreaId = device.AreaId,
            InEquipmentDepartment = device.DepartmentId == departmentId,
            OperationValid = ownerId.HasValue
                ? db.DeviceOperationHolds.Any(h => h.DeviceId == device.Id && h.DeviceCode == device.DeviceCode
                    && h.OperationKind == DeviceOperationKind.Disposal && h.OperationId == ownerId)
                : !db.DeviceOperationHolds.Any(h => h.DeviceId == device.Id || h.DeviceCode == device.DeviceCode),
            ServiceHeld = db.Set<ServiceOrderDeviceHold>().Any(h => h.DeviceId == device.Id),
            ExportGuarded = db.Set<ExportDeviceGuard>().Any(h => h.DeviceId == device.Id),
            DamageSessionStartsLater = db.Set<DeviceDamageSession>().Any(s => s.DeviceId == device.Id && s.ClosedAt == null && s.OpenedAt > now)
        });
        return facts.Select(DeviceDisposalEligibility.Classify(ownerId.HasValue));
    }

    private static int Offset(DisposalPage query) => (query.Page - 1) * query.PageSize;

    private static string SearchPattern(string search) =>
        "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
}

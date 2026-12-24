using System.Text.Json;
using CSVC.Core.Common;
using CSVC.Core.Devices;
using CSVC.Core.DeviceReceipts;
using CSVC.Core.DeviceLoans;
using CSVC.Core.DeviceTransfers;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.DamageReports;
using CSVC.Core.ServiceOrders;
using CSVC.Core.ProcurementRequests;
using CSVC.Core.Materials;
using CSVC.Core.Inventories;
using CSVC.Core.Settings;
using CSVC.UseCases.Common;
using CSVC.UseCases.History;
using CSVC.UseCases.History.DTOs;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed class ActivityHistoryRepository(CsvcDbContext db) : IActivityHistoryRepository
{
    private sealed class Row
    {
        public Guid Id { get; init; }
        public DateTimeOffset OccurredAt { get; init; }
        public string ActionCode { get; init; } = "";
        public string Outcome { get; init; } = "Success";
        public Guid? ActorId { get; init; }
        public string? Code { get; init; }
        public string? Name { get; init; }
        public Guid? RequestId { get; init; }
        public string? Reason { get; init; }
        public string? ChangedFields { get; init; }
        public string? BeforeData { get; init; }
        public string? AfterData { get; init; }
    }

    private IQueryable<ActivityHistoryDto> Visible(string category, Guid actorId, bool manager)
    {
        var rows = Source(category, actorId);
        // Global operational history is manager-only; staff see their own activity.
        if (!manager) rows = rows.Where(x => x.ActorId == actorId);
        return from row in rows
               join account0 in db.Accounts.AsNoTracking() on row.ActorId equals (Guid?)account0.Id into accounts
               from account in accounts.DefaultIfEmpty()
               join profile0 in db.UserProfiles.AsNoTracking() on account!.UserProfileId equals profile0.Id into profiles
               from profile in profiles.DefaultIfEmpty()
               select new ActivityHistoryDto
               {
                   Id = row.Id, OccurredAt = row.OccurredAt, ActionCode = row.ActionCode,
                   Outcome = row.Outcome == "Denied" || row.Outcome == "DENIED" ? AuditOutcome.Denied
                       : row.Outcome == "Failed" || row.Outcome == "FAILED" ? AuditOutcome.Failed
                       : row.Outcome == "NoChange" || row.Outcome == "NO_CHANGE" || row.Outcome == "Ignored" ? AuditOutcome.NoChange : AuditOutcome.Success,
                   BusinessOutcome = row.Outcome, ActorAccountId = row.ActorId,
                   ActorAccountCode = account == null ? null : account.AccountCode,
                   ActorFullName = profile == null ? null : profile.FullName,
                   DisplayCode = row.Code, Name = row.Name, RequestId = row.RequestId,
                   ReasonCode = row.Reason, ChangedFields = row.ChangedFields,
                   BeforeData = row.BeforeData, AfterData = row.AfterData
               };
    }

    public async Task<PagedResult<ActivityHistoryDto>> ListAsync(string category, HistoryQuery query, Guid actorId, bool manager, CancellationToken ct)
    {
        var source = Visible(category, actorId, manager);
        if (query.ActorAccountId is { } actor) source = source.Where(x => x.ActorAccountId == actor);
        if (query.RequestId is { } request) source = source.Where(x => x.RequestId == request);
        if (!string.IsNullOrWhiteSpace(query.ReasonCode)) source = source.Where(x => x.ReasonCode == query.ReasonCode.Trim());
        if (query.From is { } from) source = source.Where(x => x.OccurredAt >= from);
        if (query.To is { } to) source = source.Where(x => x.OccurredAt <= to);
        if (!string.IsNullOrWhiteSpace(query.ActionCode))
        {
            var action = query.ActionCode.Trim().ToUpperInvariant();
            source = source.Where(x => x.ActionCode.ToUpper() == action);
        }
        if (query.Outcome is { } outcome) source = source.Where(x => x.Outcome == outcome);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLowerInvariant();
            source = source.Where(x => (x.Name != null && x.Name.ToLower().Contains(term))
                || (x.DisplayCode != null && x.DisplayCode.ToLower().Contains(term))
                || x.ActionCode.ToLower().Contains(term)
                || (x.ActorAccountCode != null && x.ActorAccountCode.ToLower().Contains(term))
                || (x.ActorFullName != null && x.ActorFullName.ToLower().Contains(term)));
        }
        var total = await source.CountAsync(ct);
        var ordered = (query.SortBy, query.SortDirection) switch
        {
            (HistorySortBy.ActionCode, HistorySortDirection.Asc) => source.OrderBy(x => x.ActionCode),
            (HistorySortBy.ActionCode, _) => source.OrderByDescending(x => x.ActionCode),
            (HistorySortBy.Outcome, HistorySortDirection.Asc) => source.OrderBy(x => x.Outcome),
            (HistorySortBy.Outcome, _) => source.OrderByDescending(x => x.Outcome),
            (HistorySortBy.ActorAccountCode, HistorySortDirection.Asc) => source.OrderBy(x => x.ActorAccountCode),
            (HistorySortBy.ActorAccountCode, _) => source.OrderByDescending(x => x.ActorAccountCode),
            (_, HistorySortDirection.Asc) => source.OrderBy(x => x.OccurredAt),
            _ => source.OrderByDescending(x => x.OccurredAt)
        };
        var items = await ordered.ThenBy(x => x.Id).Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync(ct);
        return new(items, total, query.Page, query.PageSize);
    }

    public async Task<ActivityHistoryDto?> GetAsync(string category, Guid id, Guid actorId, bool manager, CancellationToken ct)
    {
        var item = await Visible(category, actorId, manager).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (item is null) return null;
        var after = item.AfterData;
        if (category == "equipment-changes")
        {
            var change = await db.Set<EquipmentChange>().AsNoTracking().Include(x => x.Uses).Include(x => x.Removed).SingleAsync(x => x.Id == id, ct);
            after = JsonSerializer.Serialize(new { change.Code, change.Kind, change.Target, change.BeforeValue, change.AfterValue,
                change.Reason, change.Notes, change.Executor, change.PerformedAt, change.RecordedAt, change.ReplacesId, change.Uses, change.Removed });
        }
        else if (category == "material-usage")
        {
            var usage = await db.Set<MaterialWorkUse>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
            after = JsonSerializer.Serialize(new { usage.Code, usage.IssueLineId, usage.Quantity, usage.Reason, usage.ReplacesId, usage.OccurredAt });
        }
        return new ActivityHistoryDto
        {
            Id = item.Id, OccurredAt = item.OccurredAt, ActionCode = item.ActionCode, Outcome = item.Outcome,
            ActorAccountId = item.ActorAccountId, ActorAccountCode = item.ActorAccountCode, ActorFullName = item.ActorFullName,
            DisplayCode = item.DisplayCode, Name = item.Name, RequestId = item.RequestId, ReasonCode = item.ReasonCode,
            ChangedFields = item.ChangedFields, BeforeData = item.BeforeData, AfterData = after, BusinessOutcome = item.BusinessOutcome
        };
    }

    public async Task<IReadOnlyList<string>> ActionsAsync(string category, Guid actorId, bool manager, CancellationToken ct)
        => await Visible(category, actorId, manager).Select(x => x.ActionCode).Distinct().OrderBy(x => x).ToListAsync(ct);

    private IQueryable<Row> Source(string category, Guid actorId) => category switch
    {
        "receipts" => from h in db.Set<DeviceReceiptHistory>().AsNoTracking()
            join d in db.Set<DeviceReceipt>() on h.ReceiptId equals d.Id
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.ReceiptCode,
                Name = d.ReceiptCode,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = null,
            },
        "loans" => from h in db.Set<DeviceLoanHistory>().AsNoTracking()
            join d in db.Set<DeviceLoan>() on h.LoanId equals d.Id
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.LoanCode,
                Name = d.LoanCode,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = null,
            },
        "transfers" => from h in db.Set<DeviceTransferHistory>().AsNoTracking()
            join d in db.Set<DeviceTransfer>() on h.TransferId equals d.Id
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.TransferCode,
                Name = d.TransferCode,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = null,
            },
        "purchase-requests" => from h in db.Set<ProcurementRequestEvent>().AsNoTracking()
            join hdoc in db.Set<ProcurementRequest>() on h.RequestId equals hdoc.Id
            where hdoc.ParentRequestId == null && hdoc.RequestType == ProcurementRequestType.Purchase
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.Action,
                ActorId = h.ActorAccountId,
                RequestId = h.CommandId ?? h.ExternalEventId,
                Reason = h.Reason,
                BeforeData = null,
                AfterData = h.Payload,
                Code = hdoc.DisplayCode,
                Name = hdoc.Title,
                Outcome = h.Outcome,
                ChangedFields = null,
            },
        "source-repair-requests" => from h in db.Set<ProcurementRequestEvent>().AsNoTracking()
            join hdoc in db.Set<ProcurementRequest>() on h.RequestId equals hdoc.Id
            where hdoc.ParentRequestId == null && hdoc.RequestType == ProcurementRequestType.Repair
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.Action,
                ActorId = h.ActorAccountId,
                RequestId = h.CommandId ?? h.ExternalEventId,
                Reason = h.Reason,
                BeforeData = null,
                AfterData = h.Payload,
                Code = hdoc.DisplayCode,
                Name = hdoc.Title,
                Outcome = h.Outcome,
                ChangedFields = null,
            },
        "purchase-tasks" => from h in db.Set<ProcurementRequestEvent>().AsNoTracking()
            join hdoc in db.Set<ProcurementRequest>() on h.RequestId equals hdoc.Id
            where hdoc.ParentRequestId != null && hdoc.RequestType == ProcurementRequestType.Purchase
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.Action,
                ActorId = h.ActorAccountId,
                RequestId = h.CommandId ?? h.ExternalEventId,
                Reason = h.Reason,
                BeforeData = null,
                AfterData = h.Payload,
                Code = hdoc.DisplayCode,
                Name = hdoc.Title,
                Outcome = h.Outcome,
                ChangedFields = null,
            },
        "source-repair-tasks" => from h in db.Set<ProcurementRequestEvent>().AsNoTracking()
            join hdoc in db.Set<ProcurementRequest>() on h.RequestId equals hdoc.Id
            where hdoc.ParentRequestId != null && hdoc.RequestType == ProcurementRequestType.Repair
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.Action,
                ActorId = h.ActorAccountId,
                RequestId = h.CommandId ?? h.ExternalEventId,
                Reason = h.Reason,
                BeforeData = null,
                AfterData = h.Payload,
                Code = hdoc.DisplayCode,
                Name = hdoc.Title,
                Outcome = h.Outcome,
                ChangedFields = null,
            },
        "repair-orders" => from h in db.Set<ServiceOrderHistory>().AsNoTracking()
            join d in db.ServiceOrders on h.ServiceOrderId equals d.Id
            where d.OrderType == ServiceOrderType.Repair && (!d.IsPrivate || d.CreatedByAccountId == actorId)
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DisplayCode,
                Name = d.DisplayCode,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = null,
            },
        "maintenance-orders" => from h in db.Set<ServiceOrderHistory>().AsNoTracking()
            join d in db.ServiceOrders on h.ServiceOrderId equals d.Id
            where d.OrderType == ServiceOrderType.Maintenance && (!d.IsPrivate || d.CreatedByAccountId == actorId)
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DisplayCode,
                Name = d.DisplayCode,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = null,
            },
        "exports" => from h in db.Set<ExportHistory>().AsNoTracking()
            join d in db.ExportSlips on h.ExportSlipId equals d.Id
            join o in db.ServiceOrders on d.ServiceOrderId equals o.Id
            where !o.IsPrivate || o.CreatedByAccountId == actorId
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DisplayCode,
                Name = d.DisplayCode,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = null,
            },
        "export-returns" => from h in db.Set<ExportReturnHistory>().AsNoTracking()
            join d in db.Set<ExportReturnSlip>() on h.ReturnSlipId equals d.Id
            join e in db.ExportSlips on d.ExportSlipId equals e.Id
            join o in db.ServiceOrders on e.ServiceOrderId equals o.Id
            where !o.IsPrivate || o.CreatedByAccountId == actorId
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = null,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DisplayCode,
                Name = d.DisplayCode,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = null,
            },
        "disposals" => from h in db.Set<DeviceDisposalEvent>().AsNoTracking()
            join d in db.DeviceDisposals on h.DisposalId equals d.Id
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.Action == DeviceDisposalEventAction.Created ? "CREATED" : h.Action == DeviceDisposalEventAction.DraftSaved ? "DRAFTSAVED" : h.Action == DeviceDisposalEventAction.Submitted ? "SUBMITTED" : h.Action == DeviceDisposalEventAction.Returned ? "RETURNED" : h.Action == DeviceDisposalEventAction.Rejected ? "REJECTED" : h.Action == DeviceDisposalEventAction.Approved ? "APPROVED" : h.Action == DeviceDisposalEventAction.Cancelled ? "CANCELLED" : h.Action == DeviceDisposalEventAction.ResultsRecorded ? "RESULTSRECORDED" : "WITHDRAWN",
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.Reason,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DisposalCode,
                Name = d.DisposalCode,
                Outcome = "Success",
                ChangedFields = null,
            },
        "damage-reports" => from h in db.Set<DamageReportHistory>().AsNoTracking()
            join d in db.DamageReports on h.DamageReportId equals d.Id
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.ReportCode,
                Name = d.IncidentDescription,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = h.ChangedFields,
            },
        "repair-requests" => from h in db.Set<DeviceHistory>().AsNoTracking()
            join d in db.Devices on h.DeviceId equals d.Id
            where h.ActionCode.StartsWith("REPAIR_REQUEST_")
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode.StartsWith("REPAIR_REQUEST_CREATED") ? "REPAIR_REQUEST_CREATED" : h.ActionCode.StartsWith("REPAIR_REQUEST_CLOSED") ? "REPAIR_REQUEST_CLOSED" : h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DeviceCode,
                Name = d.Name,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = h.ChangedFields,
            },
        "repair-tasks" => from h in db.Set<DeviceHistory>().AsNoTracking()
            join d in db.Devices on h.DeviceId equals d.Id
            where h.ActionCode.StartsWith("REPAIR_TASK_")
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode.StartsWith("REPAIR_TASK_ASSIGNED") ? "REPAIR_TASK_ASSIGNED" : h.ActionCode.StartsWith("REPAIR_TASK_STARTED") ? "REPAIR_TASK_STARTED" : h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DeviceCode,
                Name = d.Name,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = h.ChangedFields,
            },
        "maintenance-schedules" => from h in db.Set<DeviceHistory>().AsNoTracking()
            join d in db.Devices on h.DeviceId equals d.Id
            where h.ActionCode.StartsWith("MAINTENANCE_")
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DeviceCode,
                Name = d.Name,
                Outcome = h.Outcome == AuditOutcome.Success ? "Success" : h.Outcome == AuditOutcome.Denied ? "Denied" : h.Outcome == AuditOutcome.Failed ? "Failed" : "NoChange",
                ChangedFields = h.ChangedFields,
            },
        "inspections" => from h in db.Set<DamageSessionInspection>().AsNoTracking()
            join s in db.Set<DeviceDamageSession>() on h.DamageSessionId equals s.Id
            join d in db.Devices on s.DeviceId equals d.Id
            select new Row
            {
                Id = h.RequestId,
                OccurredAt = h.InspectedAt,
                ActionCode = h.Passed ? "INSPECTION_PASSED" : "INSPECTION_FAILED",
                ActorId = h.InspectedByAccountId,
                RequestId = h.RequestId,
                Reason = h.Notes,
                BeforeData = null,
                AfterData = h.Notes,
                Code = d.DeviceCode,
                Name = d.Name,
                Outcome = "Success",
                ChangedFields = null,
            },
        "material-documents" => from h in db.Set<MaterialDocumentHistory>().AsNoTracking()
            join d in db.Set<MaterialDocument>() on h.DocumentId equals d.Id
            where !db.ServiceOrders.Any(o => o.Id == d.ServiceOrderId && o.IsPrivate && o.CreatedByAccountId != actorId)
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.Action,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.Reason,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.Code,
                Name = d.Code,
                Outcome = "Success",
                ChangedFields = null,
            },
        "material-catalogs" => from h in db.Set<MaterialCatalogHistory>().AsNoTracking()
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.Action,
                ActorId = h.ActorAccountId,
                RequestId = null,
                Reason = null,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = h.Code,
                Name = h.Catalog,
                Outcome = "Success",
                ChangedFields = null,
            },
        "equipment-changes" => from h in db.Set<EquipmentChange>().AsNoTracking()
            join d in db.Devices on h.DeviceId equals d.Id
            where !db.ServiceOrders.Any(o => o.Id == h.ServiceOrderId && o.IsPrivate && o.CreatedByAccountId != actorId)
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.RecordedAt,
                ActionCode = h.ReplacesId == null ? "EQUIPMENT_CHANGE_RECORDED" : "EQUIPMENT_CHANGE_CORRECTED",
                ActorId = h.RecordedByAccountId,
                RequestId = h.RequestId,
                Reason = h.Reason,
                BeforeData = h.BeforeValue,
                AfterData = h.AfterValue,
                Code = h.Code,
                Name = d.Name,
                Outcome = "Success",
                ChangedFields = null,
            },
        "material-usage" => from h in db.Set<MaterialWorkUse>().AsNoTracking()
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ReplacesId == null ? "MATERIAL_USAGE_RECORDED" : "MATERIAL_USAGE_CORRECTED",
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.Reason,
                BeforeData = null,
                AfterData = h.Reason,
                Code = h.Code,
                Name = h.Reason,
                Outcome = "Success",
                ChangedFields = null,
            },
        "inventories" => from h in db.Set<InventoryHistory>().AsNoTracking()
            join d in db.InventorySlips on h.SlipId equals d.Id
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.ReasonCode,
                BeforeData = h.BeforeData,
                AfterData = h.AfterData,
                Code = d.DisplayCode,
                Name = d.DepartmentNameSnapshot,
                Outcome = h.Outcome,
                ChangedFields = null,
            },
        "inventory-results" => from h in db.Set<InventoryItemHistory>().AsNoTracking()
            join r in db.InventoryResults on h.ResultId equals r.Id
            join i in db.InventoryPlanItems on r.PlanItemId equals i.Id
            join v in db.InventoryPlanRevisions on i.RevisionId equals v.Id
            join d in db.InventorySlips on v.SlipId equals d.Id
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = h.ActionCode,
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = h.Reason,
                BeforeData = h.BeforeExists == null ? null : h.BeforeExists == true ? "{\"exists\":true}" : "{\"exists\":false}",
                AfterData = h.ResponseData,
                Code = d.DisplayCode,
                Name = i.DeviceNameSnapshot,
                Outcome = "Success",
                ChangedFields = null,
            },
        "settings" => from h in db.Set<EquipmentSettingsHistory>().AsNoTracking()
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.OccurredAt,
                ActionCode = "EQUIPMENT_DEPARTMENT_CHANGED",
                ActorId = h.ActorAccountId,
                RequestId = h.RequestId,
                Reason = null,
                BeforeData = h.PreviousDepartmentId == null ? null : h.PreviousDepartmentId.ToString(),
                AfterData = h.DepartmentId.ToString(),
                Code = "EQUIPMENT_DEPARTMENT",
                Name = "EQUIPMENT_DEPARTMENT",
                Outcome = "Success",
                ChangedFields = null,
            },
        "inventory-policy" => from h in db.Set<InventoryNoticePolicyHistory>().AsNoTracking()
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.ChangedAt,
                ActionCode = "INVENTORY_POLICY_CHANGED",
                ActorId = h.ChangedByAccountId,
                RequestId = h.RequestId,
                Reason = h.Reason,
                BeforeData = h.PreviousDays.ToString(),
                AfterData = h.NewDays.ToString(),
                Code = "INVENTORY_NOTICE_POLICY",
                Name = "INVENTORY_NOTICE_POLICY",
                Outcome = "Success",
                ChangedFields = null,
            },
        "inventory-notifications" => from h in db.Set<InventoryNotification>().AsNoTracking()
            join d in db.InventorySlips on h.SlipId equals d.Id
            where h.ReadAt != null
            select new Row
            {
                Id = h.Id,
                OccurredAt = h.ReadAt!.Value,
                ActionCode = "INVENTORY_NOTICE_READ",
                ActorId = h.RecipientAccountId,
                Code = d.DisplayCode,
                Name = d.DepartmentNameSnapshot,
                AfterData = h.PayloadSnapshot,
                Outcome = "Success",
                ChangedFields = null,
                RequestId = null,
                Reason = null,
                BeforeData = null,
            },
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };
}

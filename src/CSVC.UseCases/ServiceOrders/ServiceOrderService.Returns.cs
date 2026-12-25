using System.Text.Json;
using CSVC.Core.Accounts;
using CSVC.Core.Common;
using CSVC.Core.Devices;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Common;
using CSVC.UseCases.Exceptions;
using CSVC.UseCases.ServiceOrders.DTOs;

namespace CSVC.UseCases.ServiceOrders;

public sealed partial class ServiceOrderService
{
    public Task<ExportReturnDto> CreateReturnAsync(CreateExportReturnRequest request, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(null, token); Validate(request); RequireRequest(request.RequestId);
            if (request.Items is null || request.Items.Any(i => i is null)) throw Validation("Return items are required.");
            ValidateSelection(request.Items.Select(i => i.ItemNo));
            var serviceResults = new List<ServiceItemResultRequest>();
            foreach (var input in request.Items)
            {
                Validate(input);
                if (input.ConditionAtReturn is not (DeviceCondition.Good or DeviceCondition.Damaged)) throw Validation("Physical return condition must be Good or Damaged.");
                if (input.ServiceResult is not { } serviceResult) continue;
                Validate(serviceResult);
                serviceResults.Add(new ServiceItemResultRequest
                {
                    ItemNo = input.ItemNo,
                    Result = serviceResult.Result!.Value,
                    Description = serviceResult.Description,
                    Version = serviceResult.Version
                });
            }
            if (Clean(request.HandoverPersonName) is null || request.ReceivedAt == default) throw Validation("Handover person and actual receivedAt are required.");
            var hash = Hash(new { source = Code(request.ExportSlipCode), handover = Clean(request.HandoverPersonName),
                contact = Clean(request.HandoverPersonContact), receiver = Code(request.ReceivedByAccountCode), receivedAt = request.ReceivedAt.ToUniversalTime(),
                notes = Clean(request.Notes), items = request.Items.OrderBy(i => i.ItemNo).Select(i => new { i.ItemNo, i.ConditionAtReturn, note = Clean(i.ReturnNote) }) });
            if (serviceResults.Count > 0)
                hash = Hash(new { returnHash = hash, results = serviceResults.OrderBy(i => i.ItemNo)
                    .Select(i => new { i.ItemNo, i.Result, description = Clean(i.Description), i.Version }) });
            var prior = await orders.GetReturnByRequestAsync(request.RequestId, token);
            if (prior is not null)
            {
                if (prior.CreatedByAccountId != actor || prior.CreateRequestHash != hash) throw IdempotencyConflict();
                return await ToReturnDtoAsync(prior, token, await GetRepairViewerAsync(actor, token));
            }
            var now = clock.GetUtcNow();
            if (request.ReceivedAt > now) throw Validation("receivedAt cannot be in the future.");
            var order = await LoadExportAsync(request.ExportSlipCode, true, token); var export = Export(order, request.ExportSlipCode);
            if (export.Status is not (ServiceWorkflowStatus.InProgress or ServiceWorkflowStatus.Completed)) throw InvalidTransition();
            var receiver = await unitOfWork.Accounts.GetActiveByCodeAsync(request.ReceivedByAccountCode, token)
                ?? throw Validation("Receiver must be an active equipment account.");
            var role = await unitOfWork.Roles.GetByIdAsync(receiver.RoleId, token);
            if (role?.Code is not (RoleCodes.EquipmentManager or RoleCodes.EquipmentStaff)) throw Validation("Receiver must belong to equipment management.");
            var profile = await unitOfWork.UserProfiles.GetByIdAsync(receiver.UserProfileId, token) ?? throw Validation("Receiver profile is unavailable.");
            await equipment.RequireMemberAsync(role.Code, profile.DepartmentId, token);
            var selected = SelectItems(order, request.Items.Select(i => i.ItemNo));
            RequireAssignedRepairItems(order, selected);
            if (selected.Any(i => !export.Items.Any(l => l.ServiceOrderItemId == i.Id))) throw Validation("Return items must belong to the selected export.");
            await transaction.LockDevicesAsync(selected.Select(i => i.DeviceId), token);
            var slip = new ExportReturnSlip { ExportSlipId = export.Id, SequenceNo = await orders.NextReturnSequenceAsync(export.Id, token),
                DisplayCode = await codeGenerator.NextAsync(BusinessCodeKind.ExportReturnSlip, token), FacilityNameSnapshot = export.FacilityNameSnapshot,
                HandoverPersonName = Clean(request.HandoverPersonName)!, HandoverPersonContact = Clean(request.HandoverPersonContact),
                ReceivedByAccountId = receiver.Id, ReceivedAt = request.ReceivedAt.ToUniversalTime(), CreatedByAccountId = actor, CreatedAt = now,
                CreateRequestId = request.RequestId, CreateRequestHash = hash, Notes = Clean(request.Notes) };
            foreach (var item in selected)
            {
                var line = export.Items.Single(l => l.ServiceOrderItemId == item.Id);
                if (line.Result != ExportResult.Success || await returnItems.ExistsAsync(i => i.ExportSlipItemId == line.Id, token))
                    throw Conflict("EXPORT_ITEM_NOT_RETURNABLE", "Select successful export items that have not been returned.");
                if (order.OrderType == ServiceOrderType.Repair && slip.ReceivedAt < (line.ResultRecordedAt ?? export.CreatedAt))
                    throw new UseCaseException(FailureKind.Validation, "RETURN_BEFORE_EXPORT",
                        "Thời gian nhận lại thiết bị không được trước thời gian ghi nhận xuất.");
                var guard = await OwnGuardAsync(item, line, ExportGuardState.AwaitingReturn, token);
                var input = request.Items.Single(i => i.ItemNo == item.ItemNo);
                var returned = new ExportReturnSlipItem { ReturnSlipId = slip.Id, ExportSlipId = export.Id, ExportSlipItemId = line.Id,
                    DeviceCodeSnapshot = line.DeviceCodeSnapshot, DeviceNameSnapshot = line.DeviceNameSnapshot, SerialSnapshot = line.SerialSnapshot,
                    ConditionAtReturn = input.ConditionAtReturn, ReturnNote = Clean(input.ReturnNote) };
                slip.Items.Add(returned); await guards.DeleteAsync(guard, token);
                await ApplyDamageRepairResultLockedAsync(order, item, slip.ReceivedAt, token);
                await AuditReturnAsync(slip, returned, actor, "RETURN_ITEM_RECEIVED", token);
            }
            await returns.AddAsync(slip, token);
            await AuditReturnAsync(slip, null, actor, "RETURN_SLIP_RECORDED", token);
            if (serviceResults.Count > 0)
            {
                // The result checks require the return and guard deletion to be visible in the same transaction.
                await unitOfWork.CommitAsync(token);
                await RecordResultsAsync(order.DisplayCode,
                    new RecordServiceResultsRequest { RequestId = request.RequestId, Items = serviceResults }, token);
            }
            return await ToReturnDtoAsync(slip, token);
        }, ct);

    public async Task<ExportReturnDto> GetReturnAsync(string code, CancellationToken ct)
    {
        var actor = await RequireActorAsync(null, ct);
        var slip = await orders.GetReturnAsync(Code(code), ct) ?? throw Missing("EXPORT_RETURN_NOT_FOUND");
        return await ToReturnDtoAsync(slip, ct, await GetRepairViewerAsync(actor, ct));
    }
    public async Task<PagedResult<ExportReturnDto>> ListReturnsAsync(ExportReturnListQuery query, CancellationToken ct)
    {
        var actor = await RequireActorAsync(null, ct); Validate(query);
        var repairViewer = await GetRepairViewerAsync(actor, ct);
        var page = await orders.ListReturnsAsync(query, repairViewer, ct);
        var parents = await orders.GetByExportIdsAsync(page.Items.Select(r => r.ExportSlipId).Distinct().ToArray(), ct);
        var codes = await orders.AccountCodesAsync(page.Items.SelectMany(r => new[] { r.CreatedByAccountId, r.ReceivedByAccountId }).Distinct(), ct);
        var result = page.Items.Select(r => ToReturnDto(r, parents.Single(o => o.ExportSlips.Any(e => e.Id == r.ExportSlipId)), codes, repairViewer)).ToArray();
        return new(result, page.TotalCount, page.Page, page.PageSize);
    }
    public async Task<PagedResult<ServiceHistoryDto>> ReturnHistoryAsync(string code, ServiceHistoryQuery query, CancellationToken ct)
    {
        var actor = await RequireActorAsync(null, ct); Validate(query);
        var slip = await orders.GetReturnAsync(Code(code), ct) ?? throw Missing("EXPORT_RETURN_NOT_FOUND");
        var order = (await orders.GetByExportIdsAsync([slip.ExportSlipId], ct)).SingleOrDefault() ?? throw Missing("EXPORT_SLIP_NOT_FOUND");
        var visible = VisibleReturnItems(slip, order, await GetRepairViewerAsync(actor, ct)).ToArray();
        RequireDocumentRead(visible);
        return await orders.ReturnHistoryAsync(slip.Id, query, RestrictHistory(visible, slip.Items.Count), ct);
    }
    private Task AuditReturnAsync(ExportReturnSlip slip, ExportReturnSlipItem? item, Guid actor, string action, CancellationToken ct)
        => returnHistory.AddAsync(new ExportReturnHistory { ReturnSlipId = slip.Id, ReturnSlipItemId = item?.Id, RequestId = slip.CreateRequestId,
            RequestPayloadHash = slip.CreateRequestHash, TargetKey = item is null ? "header" : "item:" + item.Id,
            ActorAccountId = actor, ActionCode = action, Outcome = AuditOutcome.Success, OccurredAt = clock.GetUtcNow(),
            AfterData = JsonSerializer.Serialize(new { returnCode = slip.DisplayCode, deviceCode = item?.DeviceCodeSnapshot,
                conditionAtReturn = item?.ConditionAtReturn.ToString(), receivedAt = slip.ReceivedAt, createdAt = slip.CreatedAt }) }, ct);
    private async Task<ExportReturnDto> ToReturnDtoAsync(ExportReturnSlip slip, CancellationToken ct, Guid? repairViewer = null)
    {
        var order = (await orders.GetByExportIdsAsync([slip.ExportSlipId], ct)).SingleOrDefault() ?? throw Missing("EXPORT_SLIP_NOT_FOUND");
        var codes = await orders.AccountCodesAsync([slip.CreatedByAccountId, slip.ReceivedByAccountId], ct);
        return ToReturnDto(slip, order, codes, repairViewer);
    }
    private static IEnumerable<ServiceOrderItem> VisibleReturnItems(ExportReturnSlip slip, ServiceOrder order, Guid? repairViewer)
    {
        var export = order.ExportSlips.Single(e => e.Id == slip.ExportSlipId);
        return VisibleExportItems(export, order, repairViewer).Where(item =>
            export.Items.Any(line => line.ServiceOrderItemId == item.Id && slip.Items.Any(returned => returned.ExportSlipItemId == line.Id)));
    }

    private static ExportReturnDto ToReturnDto(ExportReturnSlip slip, ServiceOrder order, IReadOnlyDictionary<Guid,string> codes, Guid? repairViewer)
    {
        var export = order.ExportSlips.Single(e => e.Id == slip.ExportSlipId);
        var visible = VisibleReturnItems(slip, order, repairViewer).ToDictionary(item => item.Id);
        RequireDocumentRead(visible.Values);
        var exportedById = export.Items.ToDictionary(line => line.Id);
        var allVisible = visible.Count == slip.Items.Count;
        return new(slip.DisplayCode, export.DisplayCode, slip.SequenceNo, slip.Status, slip.FacilityNameSnapshot,
            slip.HandoverPersonName, slip.HandoverPersonContact, ActorCode(codes, slip.ReceivedByAccountId)!, slip.ReceivedAt,
            ActorCode(codes, slip.CreatedByAccountId)!, slip.CreatedAt, allVisible ? slip.Notes : null, slip.Version,
            slip.Items.Where(i => visible.ContainsKey(exportedById[i.ExportSlipItemId].ServiceOrderItemId))
                .Select(i => new ExportReturnItemDto(visible[exportedById[i.ExportSlipItemId].ServiceOrderItemId].ItemNo,
                i.DeviceCodeSnapshot, i.DeviceNameSnapshot, i.SerialSnapshot, i.ConditionAtReturn, i.ReturnNote)).OrderBy(i => i.ItemNo).ToArray());
    }
}

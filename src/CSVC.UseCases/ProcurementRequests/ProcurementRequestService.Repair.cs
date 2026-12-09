using CSVC.Core.Accounts;
using CSVC.Core.ProcurementRequests;
using CSVC.Core.ServiceOrders;

namespace CSVC.UseCases.ProcurementRequests;

public sealed partial class ProcurementRequestService
{
    private static bool UsesRepairLineWorkflow(ProcurementRequest request)
        => request.RequestType == ProcurementRequestType.Repair && request.WorkflowVersion >= 2
            && (request.IsRepairLineTask || (request.ParentRequestId is null && request.AssigneeAccountId is null
                && request.Tasks.All(t => t.IsRepairLineTask)));

    private async Task<IReadOnlyList<RepairResultDto>> RepairResultsAsync(IReadOnlyList<RequestDocumentDto> documents, CancellationToken ct)
    {
        var results = new List<RepairResultDto>();
        foreach (var document in documents.Where(d => d.Kind == RequestDocumentKind.Repair))
        {
            var order = (await services.GetAggregateAsync(document.DocumentCode, false, ct))!;
            foreach (var item in order.Items)
            {
                var shipments = order.ExportSlips.SelectMany(slip => slip.Items
                    .Where(line => line.ServiceOrderItemId == item.Id)
                    .Select(line => new RepairShipmentDto(slip.DisplayCode, line.Result?.ToString(),
                        line.ResultRecordedAt, line.ReturnItem?.ReturnSlip.DisplayCode, line.ReturnItem?.ReturnSlip.ReceivedAt)))
                    .ToArray();
                results.Add(new(item.DeviceCodeSnapshot, item.ExecutionStatus?.ToString(), item.ResultDescription, item.ResultRecordedAt)
                {
                    SourceLineCode = document.Bindings.FirstOrDefault(b => b.DeviceCode == item.DeviceCodeSnapshot)?.SourceLineCode,
                    OrderCode = order.DisplayCode, OrderStatus = document.Status, TaskCode = order.SourceRequestCode,
                    ItemNo = item.ItemNo, StartedAt = order.CreatedAt, Shipments = shipments
                });
            }
        }
        return results.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.OrderCode).ToArray();
    }

    private static bool HasRepairResult(RepairResultDto result)
        => result.Outcome is nameof(ServiceItemStatus.Completed) or nameof(ServiceItemStatus.Failed) or nameof(ServiceItemStatus.NotExecuted);

    private static bool AwaitsReturn(RepairShipmentDto shipment)
        => shipment.ExportResult == nameof(ExportResult.Success) && shipment.ReturnCode is null;

    private const string RepairClosedAction = "REPAIR_REQUEST_CLOSED";

    private sealed record RepairClosureScope(string[] StoppedLineCodes);

    private async Task<IReadOnlyList<string>> StoppedRepairLinesAsync(ProcurementRequest request, CancellationToken ct)
    {
        if (request.Result != "ClosedEarly") return [];
        var closure = await events.FirstOrDefaultAsync(e => e.RequestId == request.Id && e.Action == RepairClosedAction && e.CommandId != null, ct);
        return closure?.Payload is { } payload ? ProcurementJson.Read<RepairClosureScope>(payload).StoppedLineCodes : [];
    }

    private static bool RepairCloseNeedsReason(ProcurementRequest request)
        => request.RequiresReview || request.MappingIssue is not null || request.Tasks.Any(t => t.AcceptanceDecision == "Rejected");

    public Task CloseRepairRequestAsync(string code, CloseRepairRequest input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ReadActorAsync(token);
            if (actor.Role != RoleCodes.EquipmentManager) throw ForbiddenSource();
            Validate(input);
            var request = await requests.GetAsync(code, true, token) ?? throw Missing();
            var hash = CommandHash(request.DisplayCode, input);
            if (await ReplayCommandAsync(request, input.RequestId, actor.Id, hash, token)) return true;
            await EditableAsync(code, input.Version, token);
            if (request.ParentRequestId is not null || !UsesRepairLineWorkflow(request))
                throw Conflict("REPAIR_REQUEST_NOT_ELIGIBLE", "Close the parent repair request using the line assignment workflow.");

            var documents = await workflow.DocumentsAsync(request, token);
            if (documents.Any(d => d.Open))
                throw Conflict("SOURCE_DOCUMENTS_OPEN", "Finish all open repair documents before closing the request.");
            var results = await RepairResultsAsync(documents, token);
            if (results.SelectMany(r => r.Shipments).Any(AwaitsReturn))
                throw Conflict("EXPORT_RETURN_PENDING", "Receive all exported devices before closing the request.");

            var latestResults = request.Lines.ToDictionary(l => l.SourceLineCode,
                l => results.FirstOrDefault(r => r.SourceLineCode == l.SourceLineCode && r.OrderStatus != nameof(ServiceWorkflowStatus.Canceled)));
            var unfinished = latestResults.Where(pair => pair.Value is null || !HasRepairResult(pair.Value)).Select(pair => pair.Key).ToArray();
            var expected = input.StopLineCodes.Select(code => CSVC.Core.Common.BusinessCode.Normalize(code) ?? string.Empty).ToArray();
            if (expected.Length != unfinished.Length || !unfinished.ToHashSet().SetEquals(expected))
                throw Conflict("REPAIR_CLOSE_SCOPE_CHANGED", "Reload and explicitly confirm each unfinished line.");
            var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
            if ((unfinished.Length > 0 || RepairCloseNeedsReason(request)) && reason is null)
                throw Invalid("A reason is required to close unfinished, disputed or unmapped work.");

            foreach (var orderCode in results.Select(r => r.OrderCode).Distinct())
            {
                var order = (await services.GetAggregateAsync(orderCode!, false, token))!;
                if (await serviceHolds.ExistsAsync(h => h.ServiceOrderId == order.Id, token))
                    throw Conflict("REPAIR_HOLD_PENDING", "Reconcile remaining device reservations before closing the request.");
            }

            var closedAt = clock.GetUtcNow();
            foreach (var task in request.Tasks.Where(t => t.Status is not (ProcurementRequestStatus.Completed or ProcurementRequestStatus.Cancelled)))
            {
                var stopped = unfinished.Contains(task.RepairSourceLineCode);
                task.Status = stopped ? ProcurementRequestStatus.Cancelled : ProcurementRequestStatus.Completed;
                task.Result = stopped ? "NotContinued" : latestResults[task.RepairSourceLineCode!]!.Outcome;
                task.ResultReason = stopped ? reason : null;
                task.ClosedAt = closedAt;
                task.Version++;
                await AuditAsync(task, actor.Id, RepairClosedAction, task.Result!, reason, token);
            }

            request.Status = ProcurementRequestStatus.Completed;
            request.Result = unfinished.Length > 0 ? "ClosedEarly"
                : latestResults.Values.All(r => r?.Outcome == nameof(ServiceItemStatus.Completed)) ? "Success" : "CompletedWithIssues";
            request.ResultReason = reason;
            request.ClosedAt = closedAt;
            request.Version++;
            await CommandEventAsync(request, input.RequestId, actor.Id, hash, RepairClosedAction, request.Result,
                new { reason, stoppedLineCodes = unfinished, results = latestResults.Select(pair => new
                    { sourceLineCode = pair.Key, outcome = unfinished.Contains(pair.Key) ? "NotContinued" : pair.Value?.Outcome, orderCode = pair.Value?.OrderCode }) }, token);
            return true;
        }, ct);
}

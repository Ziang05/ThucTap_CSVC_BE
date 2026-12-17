using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using CSVC.UseCases.Exceptions;

namespace CSVC.UseCases.DeviceDisposals;

public sealed partial class DeviceDisposalService
{
    public async Task<DisposalDetail> CreateAsync(CreateDisposalRequest request, CancellationToken ct)
    {
        var code = await writer.CreateAsync(request, async (draft, actor, input, token) =>
        {
            draft.ReplaceDraftItems(await LoadSnapshotsAsync(input.DeviceCodes, token));
            await RequireDraftDevicesAsync(draft.Items.ToArray(), actor, draft.CreatedAt, token);
        }, ct);
        return await DetailAsync(code, ct);
    }

    public Task SaveDraftAsync(string code, SaveDisposalDraftRequest request, CancellationToken ct) =>
        writer.ChangeAsync(code, DisposalAction.SaveDraft, request, async (draft, actor, input, _, at, token) =>
        {
            var snapshots = await LoadSnapshotsAsync(input.DeviceCodes, token);
            var existingIds = draft.Items.Select(item => item.DeviceId).ToHashSet();
            var before = Snapshot(draft);
            await repository.DeleteDraftItemsAsync(draft, token);
            draft.ReplaceDraftItems(snapshots);
            await RequireDraftDevicesAsync(draft.Items.Where(item => !existingIds.Contains(item.DeviceId)).ToArray(), actor, at, token);
            draft.SaveDraft(input.Reason, input.Notes, at);
            return new DisposalAuditChange(before, Snapshot(draft));
        }, ct);

    private async Task RequireDraftDevicesAsync(DeviceDisposalItem[] items, DeviceDisposalActor actor, DateTimeOffset at, CancellationToken ct)
    {
        if (items.Length == 0) return;
        await transaction.LockDevicesAsync(items.Select(item => item.DeviceId), ct);
        await eligibility.RequireAsync(items, actor.EquipmentDepartmentId, null, at, ct);
    }

    public Task CancelAsync(string code, CancelDisposalRequest request, CancellationToken ct) =>
        writer.ChangeAsync(code, DisposalAction.Cancel, request, (draft, _, input, _, at, _) =>
        {
            var before = DisposalAuditData.From(draft);
            draft.Cancel(at);
            return Task.FromResult(new DisposalAuditChange(before, DisposalAuditData.From(draft), input.Reason));
        }, ct);

    public Task SubmitAsync(string code, VersionedDisposalRequest request, CancellationToken ct) =>
        writer.ChangeAsync(code, DisposalAction.SubmitDraft, request, async (draft, actor, _, _, at, token) =>
        {
            if (draft.Reason is null || draft.Items.Count == 0)
                throw new UseCaseException(FailureKind.Validation, "DISPOSAL_DRAFT_INCOMPLETE",
                    "A reason and at least one device are required before submission.");

            var items = draft.Items.OrderBy(x => x.LineNo).ToArray();
            await transaction.LockDevicesAsync(items.Select(x => x.DeviceId), token);
            await eligibility.RequireAsync(items, actor.EquipmentDepartmentId, null, at, token);
            var snapshots = await LoadSnapshotsAsync(items.Select(x => x.DeviceCodeSnapshot).ToArray(), token);
            var before = Snapshot(draft);
            foreach (var device in snapshots)
            {
                if (!await uow.DeviceOperationHolds.TryAcquireAsync(new DeviceOperationHold
                {
                    DeviceId = device.DeviceId,
                    DeviceCode = device.DeviceCode,
                    OperationKind = DeviceOperationKind.Disposal,
                    OperationId = draft.Id,
                    HeldAt = at
                }, token))
                    throw new UseCaseException(FailureKind.Conflict, "DEVICE_BUSY", $"Device {device.DeviceCode} is reserved.");
            }
            draft.Submit(snapshots.ToDictionary(x => x.DeviceId), at);
            return new DisposalAuditChange(before, Snapshot(draft));
        }, ct);

    public Task ApproveAsync(string code, ApproveDisposalRequest request, CancellationToken ct) =>
        writer.ChangeAsync(code, DisposalAction.Approve, request, async (draft, actor, input, _, at, token) =>
        {
            var items = draft.Items.OrderBy(x => x.LineNo).ToArray();
            await transaction.LockDevicesAsync(items.Select(x => x.DeviceId), token);
            await eligibility.RequireAsync(items, actor.EquipmentDepartmentId, draft.Id, at, token);
            var before = DisposalAuditData.From(draft);
            draft.Approve(actor.AccountId, input.DecisionReference, at);
            return new DisposalAuditChange(before, DisposalAuditData.From(draft) with { Notes = input.Notes });
        }, ct);

    public Task WithdrawAsync(string code, VersionedDisposalRequest request, CancellationToken ct) =>
        ResolveSubmissionAsync(code, DisposalAction.Withdraw, request, ct);

    public Task ReturnAsync(string code, ReviewDisposalRequest request, CancellationToken ct) =>
        ResolveSubmissionAsync(code, DisposalAction.ReturnForRevision, request, ct);

    public Task RejectAsync(string code, ReviewDisposalRequest request, CancellationToken ct) =>
        ResolveSubmissionAsync(code, DisposalAction.Reject, request, ct);

    private Task ResolveSubmissionAsync<T>(string code, DisposalAction action, T request, CancellationToken ct)
        where T : VersionedDisposalRequest =>
        writer.ChangeAsync(code, action, request, async (draft, _, input, _, at, token) =>
        {
            var before = DisposalAuditData.From(draft);
            foreach (var item in draft.Items.OrderBy(x => x.DeviceId))
                await uow.DeviceOperationHolds.ReleaseAsync(item.DeviceCodeSnapshot, DeviceOperationKind.Disposal, draft.Id, token);
            if (action == DisposalAction.Reject) draft.Reject(at);
            else draft.ReopenDraft(at);
            return new DisposalAuditChange(before, DisposalAuditData.From(draft), (input as ReviewDisposalRequest)?.Reason);
        }, ct);

    public Task RecordResultsAsync(string code, RecordDisposalResultsRequest request, CancellationToken ct) =>
        writer.ChangeAsync(code, DisposalAction.RecordResults, request, async (draft, actor, input, eventId, at, token) =>
        {
            var itemsByCode = draft.Items.ToDictionary(item => item.DeviceCodeSnapshot);
            var selected = input.Items.Select(result => (Result: result,
                Item: itemsByCode.GetValueOrDefault(result.DeviceCode) ?? throw Invalid("DISPOSAL_RESULT_INVALID")))
                .OrderBy(entry => entry.Item.LineNo).ToArray();
            foreach (var (result, item) in selected)
            {
                if (item.ResultStatus != DeviceDisposalResultStatus.Pending)
                    throw new UseCaseException(FailureKind.Conflict, "DISPOSAL_RESULT_ALREADY_RECORDED",
                        $"Device {item.DeviceCodeSnapshot} already has a result.");
                if (result.ResultStatus == DeviceDisposalResultStatus.Disposed
                    && (result.PerformedAt < draft.ApprovedAt || result.PerformedAt > at))
                    throw Invalid("DISPOSAL_RESULT_INVALID");
            }

            await transaction.LockDevicesAsync(selected.Select(entry => entry.Item.DeviceId), token);
            var disposedItems = selected.Where(entry => entry.Result.ResultStatus == DeviceDisposalResultStatus.Disposed)
                .Select(entry => entry.Item).ToArray();
            var disposedIds = disposedItems.Select(item => item.DeviceId).ToArray();
            await eligibility.RequireAsync(disposedItems, actor.EquipmentDepartmentId, draft.Id, at, token);
            var devices = await repository.LoadDevicesTrackedAsync(disposedIds, token);
            var sessions = await repository.LoadOpenDamageSessionsTrackedAsync(disposedIds, token);
            var before = DisposalAuditData.From(draft, selected.Select(entry => DisposalAuditLine.From(entry.Item)).ToArray());
            var outcomes = new List<DisposalLineResult>(selected.Length);
            foreach (var (result, item) in selected)
            {
                Guid? closedSessionId = null;
                if (result.ResultStatus == DeviceDisposalResultStatus.Disposed)
                {
                    devices[item.DeviceId].MarkDisposed(at);
                    if (sessions.TryGetValue(item.DeviceId, out var session))
                    {
                        session.ClosedAt = at;
                        session.ClosedByAccountId = actor.AccountId;
                        session.Version++;
                        closedSessionId = session.Id;
                    }
                }
                outcomes.Add(new(item.DeviceId, result.ResultStatus, result.PerformedAt, result.EvidenceReference,
                    result.Reason, result.Notes, closedSessionId));
                await uow.DeviceOperationHolds.ReleaseAsync(item.DeviceCodeSnapshot, DeviceOperationKind.Disposal, draft.Id, token);
            }
            draft.RecordResults(eventId, actor.AccountId, at, outcomes);
            return new DisposalAuditChange(before,
                DisposalAuditData.From(draft, selected.Select(entry => DisposalAuditLine.From(entry.Item)).ToArray()));
        }, ct);

    private async Task<DisposalDeviceSnapshot[]> LoadSnapshotsAsync(IReadOnlyList<string> codes, CancellationToken ct)
    {
        var devices = (await repository.ReadSnapshotsAsync(codes, ct)).ToDictionary(x => x.DeviceCode);
        return codes.Select(code => devices.GetValueOrDefault(code)
            ?? throw new UseCaseException(FailureKind.NotFound, "DEVICE_NOT_FOUND", $"Device {code} was not found.")).ToArray();
    }

    private static DisposalAuditData Snapshot(DeviceDisposal draft) =>
        DisposalAuditData.From(draft, draft.Items.OrderBy(x => x.LineNo).Select(DisposalAuditLine.From).ToArray());
}

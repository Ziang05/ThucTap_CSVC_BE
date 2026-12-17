using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Exceptions;

namespace CSVC.UseCases.DeviceDisposals;

public sealed record DisposalAuditLine(int LineNo, string DeviceCode, string DeviceName, string DepartmentCode,
    string? AreaCode, DeviceCondition Condition, DeviceDisposalResultStatus ResultStatus, DateTimeOffset? RecordedAt,
    DateTimeOffset? PerformedAt, string? EvidenceReference, string? ResultReason, string? ResultNotes, DateTimeOffset? DamageSessionClosedAt)
{
    public static DisposalAuditLine From(DeviceDisposalItem item) => new(item.LineNo, item.DeviceCodeSnapshot, item.DeviceNameSnapshot,
        item.DepartmentCodeSnapshot, item.AreaCodeSnapshot, item.ConditionSnapshot, item.ResultStatus, item.RecordedAt,
        item.PerformedAt, item.EvidenceReference, item.ResultReason, item.ResultNotes,
        item.ClosedDamageSessionId.HasValue ? item.RecordedAt : null);
}

public sealed record DisposalAuditData(int Version, DeviceDisposalStatus Status, int SubmissionNo, string? Reason, string? Notes,
    string? DecisionReference, IReadOnlyList<DisposalAuditLine>? Items)
{
    public static DisposalAuditData From(DeviceDisposal disposal, IReadOnlyList<DisposalAuditLine>? items = null) =>
        new(disposal.Version, disposal.Status, disposal.SubmissionNo, disposal.Reason, disposal.Notes, disposal.DecisionReference, items);
}

public sealed record DisposalAuditChange(DisposalAuditData Before, DisposalAuditData After, string? Reason = null);

public sealed class DeviceDisposalWrite(IInventoryTransaction transaction, IDeviceDisposalRepository repository,
    DeviceDisposalAccess access, IBusinessCodeGenerator codes, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public Task<string> CreateAsync(CreateDisposalRequest request,
        Func<DeviceDisposal, DeviceDisposalActor, CreateDisposalRequest, CancellationToken, Task> populate, CancellationToken ct) =>
        transaction.ExecuteAsync(async token =>
        {
            var actor = await access.RequireAsync(token);
            DeviceDisposalAccess.RequireStaff(actor);
            RequireRequestId(request.RequestId);
            var normalized = request with
            {
                Reason = Text(request.Reason, 1000), Notes = Text(request.Notes, 2000), DeviceCodes = DeviceCodes(request.DeviceCodes)
            };
            const DeviceDisposalEventAction action = DeviceDisposalEventAction.Created;
            var hash = Hash(action, null, null, new { normalized.Reason, normalized.Notes, normalized.DeviceCodes });
            var prior = await repository.FindRequestAsync(request.RequestId, token);
            if (prior is not null)
            {
                RequireReplay(prior, actor.AccountId, action, hash, null);
                return await repository.GetCodeAsync(prior.DisposalId, token);
            }

            var code = await codes.NextAsync(BusinessCodeKind.DeviceDisposal, token);
            var disposal = new DeviceDisposal(code, actor.AccountId, clock.GetUtcNow(), normalized.Reason, normalized.Notes);
            await populate(disposal, actor, normalized, token);
            if (disposal.Version != 1 || disposal.Status != DeviceDisposalStatus.Draft)
                throw new InvalidOperationException("A disposal must be created as a version 1 draft.");
            repository.Add(disposal);
            var after = DisposalAuditData.From(disposal, disposal.Items.Select(DisposalAuditLine.From).ToArray());
            repository.AddEvent(BuildEvent(Guid.NewGuid(), disposal, request.RequestId, hash, action, actor.AccountId,
                null, null, after, null));
            return code;
        }, ct);

    public async Task ChangeAsync<T>(string code, DisposalAction action, T request,
        Func<DeviceDisposal, DeviceDisposalActor, T, Guid, DateTimeOffset, CancellationToken, Task<DisposalAuditChange>> apply,
        CancellationToken ct) where T : VersionedDisposalRequest
    {
        await transaction.ExecuteAsync(async token =>
        {
            var actor = await access.RequireAsync(token);
            var normalizedCode = DeviceDisposalService.NormalizeCode(code);
            var disposal = await repository.FindForUpdateAsync(normalizedCode, actor.CreatorScope, token)
                ?? throw DeviceDisposalAccess.NotFound();
            if (!actor.CanAct(action, disposal.CreatedByAccountId))
                throw DeviceDisposalAccess.Forbidden();
            RequireRequestId(request.RequestId);
            if (request.Version < 1) throw DeviceDisposalService.Invalid();

            var (normalized, payload) = Normalize(request);
            var eventAction = ToEventAction(action);
            var hash = Hash(eventAction, disposal.DisposalCode, request.Version, payload);
            var prior = await repository.FindRequestAsync(request.RequestId, token);
            if (prior is not null)
            {
                RequireReplay(prior, actor.AccountId, eventAction, hash, disposal.Id);
                return false;
            }
            if (disposal.Version != request.Version)
                throw new UseCaseException(FailureKind.Conflict, "VERSION_CONFLICT", "The disposal changed. Reload it before saving.");
            if (!actor.AllowedActions(disposal.Status, disposal.CreatedByAccountId).Contains(action))
                throw new UseCaseException(FailureKind.Conflict, "DISPOSAL_INVALID_STATE", "The disposal is not in a state that allows this action.");

            var previousStatus = disposal.Status;
            var eventId = Guid.NewGuid();
            var change = await apply(disposal, actor, normalized, eventId, clock.GetUtcNow(), token);
            if (disposal.Version != request.Version + 1)
                throw new InvalidOperationException("A disposal command must advance the version exactly once.");
            repository.AddEvent(BuildEvent(eventId, disposal, request.RequestId, hash, eventAction, actor.AccountId,
                previousStatus, change.Before, change.After, change.Reason));
            return true;
        }, ct);
    }

    private static DeviceDisposalEvent BuildEvent(Guid eventId, DeviceDisposal disposal, Guid requestId, string hash,
        DeviceDisposalEventAction action, Guid actorId, DeviceDisposalStatus? fromStatus, DisposalAuditData? before,
        DisposalAuditData after, string? reason) => new()
    {
        Id = eventId,
        DisposalId = disposal.Id,
        RequestId = requestId,
        RequestHash = hash,
        Action = action,
        ActorAccountId = actorId,
        OccurredAt = disposal.UpdatedAt,
        FromStatus = fromStatus,
        ToStatus = disposal.Status,
        VersionAfter = disposal.Version,
        SubmissionNo = disposal.SubmissionNo,
        Reason = reason,
        BeforeData = before is null ? null : JsonSerializer.Serialize(before, Json),
        AfterData = JsonSerializer.Serialize(after, Json)
    };

    private static string Hash(DeviceDisposalEventAction action, string? code, int? version, object? payload) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { action, code, version, payload }, Json)));

    private static void RequireReplay(DeviceDisposalEvent prior, Guid accountId, DeviceDisposalEventAction action,
        string hash, Guid? disposalId)
    {
        if (prior.ActorAccountId != accountId || prior.Action != action || prior.RequestHash != hash
            || disposalId.HasValue && prior.DisposalId != disposalId)
            throw new UseCaseException(FailureKind.Conflict, "IDEMPOTENCY_CONFLICT", "This request identifier belongs to another disposal command.");
    }

    private static DeviceDisposalEventAction ToEventAction(DisposalAction action) => action switch
    {
        DisposalAction.SaveDraft => DeviceDisposalEventAction.DraftSaved,
        DisposalAction.SubmitDraft => DeviceDisposalEventAction.Submitted,
        DisposalAction.Cancel => DeviceDisposalEventAction.Cancelled,
        DisposalAction.Withdraw => DeviceDisposalEventAction.Withdrawn,
        DisposalAction.ReturnForRevision => DeviceDisposalEventAction.Returned,
        DisposalAction.Reject => DeviceDisposalEventAction.Rejected,
        DisposalAction.Approve => DeviceDisposalEventAction.Approved,
        DisposalAction.RecordResults => DeviceDisposalEventAction.ResultsRecorded,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static (T Request, object? Payload) Normalize<T>(T request) where T : VersionedDisposalRequest
    {
        (VersionedDisposalRequest Request, object? Payload) normalized = request switch
        {
            SaveDisposalDraftRequest draft => NormalizeDraft(draft),
            CancelDisposalRequest cancel => NormalizeCancel(cancel),
            ReviewDisposalRequest review => NormalizeReview(review),
            ApproveDisposalRequest approve => NormalizeApproval(approve),
            RecordDisposalResultsRequest results => NormalizeResults(results),
            _ => (request, null)
        };
        return ((T)normalized.Request, normalized.Payload);
    }

    private static (VersionedDisposalRequest, object) NormalizeDraft(SaveDisposalDraftRequest draft)
    {
        var normalized = draft with { Reason = Text(draft.Reason, 1000), Notes = Text(draft.Notes, 2000), DeviceCodes = DeviceCodes(draft.DeviceCodes) };
        return (normalized, new { normalized.Reason, normalized.Notes, normalized.DeviceCodes });
    }

    private static (VersionedDisposalRequest, object) NormalizeCancel(CancelDisposalRequest cancel)
    {
        var normalized = cancel with { Reason = Text(cancel.Reason, 1000) };
        return (normalized, new { normalized.Reason });
    }

    private static (VersionedDisposalRequest, object) NormalizeReview(ReviewDisposalRequest review)
    {
        var normalized = review with { Reason = Text(review.Reason, 1000) ?? throw DeviceDisposalService.Invalid() };
        return (normalized, new { normalized.Reason });
    }

    private static (VersionedDisposalRequest, object) NormalizeApproval(ApproveDisposalRequest approve)
    {
        var normalized = approve with
        {
            DecisionReference = Text(approve.DecisionReference, 100) ?? throw DeviceDisposalService.Invalid(),
            Notes = Text(approve.Notes, 2000)
        };
        return (normalized, new { normalized.DecisionReference, normalized.Notes });
    }

    private static (VersionedDisposalRequest, object) NormalizeResults(RecordDisposalResultsRequest results)
    {
        if (results.Items is not { Length: >= 1 and <= DeviceDisposal.MaxItems } || results.Items.Any(x => x is null))
            throw DeviceDisposalService.Invalid();
        var items = results.Items.Select(item => item with
        {
            DeviceCode = DeviceDisposalService.NormalizeCode(item.DeviceCode),
            PerformedAt = item.PerformedAt?.ToUniversalTime(),
            EvidenceReference = Text(item.EvidenceReference, 100), Reason = Text(item.Reason, 1000), Notes = Text(item.Notes, 2000)
        }).OrderBy(item => item.DeviceCode, StringComparer.Ordinal).ToArray();
        if (items.Select(x => x.DeviceCode).Distinct(StringComparer.Ordinal).Count() != items.Length
            || items.Any(x => x.ResultStatus is not (DeviceDisposalResultStatus.Disposed or DeviceDisposalResultStatus.NotPerformed)))
            throw DeviceDisposalService.Invalid();
        if (items.Any(x => x.ResultStatus == DeviceDisposalResultStatus.Disposed
                ? x.PerformedAt is null || x.EvidenceReference is null || x.Reason is not null
                : x.PerformedAt is not null || x.EvidenceReference is not null || x.Reason is null))
            throw DeviceDisposalService.Invalid("DISPOSAL_RESULT_INVALID");
        return (results with { Items = items }, new { Items = items });
    }

    private static string[] DeviceCodes(string[]? codes)
    {
        if (codes is null || codes.Length > DeviceDisposal.MaxItems) throw DeviceDisposalService.Invalid();
        var normalized = codes.Select(DeviceDisposalService.NormalizeCode).ToArray();
        return normalized.Distinct(StringComparer.Ordinal).Count() == normalized.Length
            ? normalized : throw DeviceDisposalService.Invalid();
    }

    private static string? Text(string? text, int length)
    {
        var normalized = text?.Trim();
        if (normalized?.Length > length) throw DeviceDisposalService.Invalid();
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private static void RequireRequestId(Guid requestId)
    {
        if (requestId == Guid.Empty) throw DeviceDisposalService.Invalid();
    }
}

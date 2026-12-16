using CSVC.Core.Devices;

namespace CSVC.Core.DeviceDisposals;

public enum DeviceDisposalResultStatus { Pending, Disposed, NotPerformed }

public sealed record DisposalDeviceSnapshot(Guid DeviceId, string DeviceCode, string DeviceName, Guid DepartmentId,
    string DepartmentCode, Guid? AreaId, string? AreaCode, DeviceCondition Condition);

public sealed record DisposalLineResult(Guid DeviceId, DeviceDisposalResultStatus Status, DateTimeOffset? PerformedAt,
    string? EvidenceReference, string? Reason, string? Notes, Guid? ClosedDamageSessionId = null)
{
    internal DisposalLineResult Normalize(DateTimeOffset approvedAt, DateTimeOffset recordedAt)
    {
        var result = this with
        {
            PerformedAt = PerformedAt?.ToUniversalTime(),
            EvidenceReference = DeviceDisposal.NormalizeText(EvidenceReference, 100),
            Reason = DeviceDisposal.NormalizeText(Reason, 1000),
            Notes = DeviceDisposal.NormalizeText(Notes, 2000)
        };
        return Status switch
        {
            DeviceDisposalResultStatus.Disposed when result.PerformedAt >= approvedAt && result.PerformedAt <= recordedAt
                && result.EvidenceReference is not null && result.Reason is null => result,
            DeviceDisposalResultStatus.NotPerformed when result.Reason is not null && result.PerformedAt is null
                && result.EvidenceReference is null && ClosedDamageSessionId is null => result,
            _ => throw new ArgumentException("The result fields do not match the selected outcome.")
        };
    }
}

public sealed class DeviceDisposalItem
{
    private DeviceDisposalItem() { }

    internal DeviceDisposalItem(Guid disposalId, int lineNo, DisposalDeviceSnapshot snapshot)
    {
        DisposalId = disposalId;
        DeviceId = snapshot.DeviceId;
        LineNo = lineNo;
        CaptureSnapshot(snapshot);
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid DisposalId { get; private set; }
    public Guid DeviceId { get; private set; }
    public int LineNo { get; private set; }
    public string DeviceCodeSnapshot { get; private set; } = null!;
    public string DeviceNameSnapshot { get; private set; } = null!;
    public Guid DepartmentIdSnapshot { get; private set; }
    public string DepartmentCodeSnapshot { get; private set; } = null!;
    public Guid? AreaIdSnapshot { get; private set; }
    public string? AreaCodeSnapshot { get; private set; }
    public DeviceCondition ConditionSnapshot { get; private set; }
    public DeviceDisposalResultStatus ResultStatus { get; private set; } = DeviceDisposalResultStatus.Pending;
    public Guid? ResultEventId { get; private set; }
    public DateTimeOffset? RecordedAt { get; private set; }
    public Guid? RecordedByAccountId { get; private set; }
    public DateTimeOffset? PerformedAt { get; private set; }
    public string? EvidenceReference { get; private set; }
    public string? ResultReason { get; private set; }
    public string? ResultNotes { get; private set; }
    public Guid? ClosedDamageSessionId { get; private set; }

    internal void CaptureSnapshot(DisposalDeviceSnapshot snapshot)
    {
        if (ResultStatus != DeviceDisposalResultStatus.Pending || snapshot.DeviceId != DeviceId)
            throw new InvalidOperationException("The snapshot must belong to this pending device.");
        DeviceCodeSnapshot = snapshot.DeviceCode;
        DeviceNameSnapshot = snapshot.DeviceName;
        DepartmentIdSnapshot = snapshot.DepartmentId;
        DepartmentCodeSnapshot = snapshot.DepartmentCode;
        AreaIdSnapshot = snapshot.AreaId;
        AreaCodeSnapshot = snapshot.AreaCode;
        ConditionSnapshot = snapshot.Condition;
    }

    internal void RecordResult(Guid eventId, Guid actorId, DateTimeOffset now, DisposalLineResult result)
    {
        ResultStatus = result.Status;
        ResultEventId = eventId;
        RecordedAt = now;
        RecordedByAccountId = actorId;
        PerformedAt = result.PerformedAt;
        EvidenceReference = result.EvidenceReference;
        ResultReason = result.Reason;
        ResultNotes = result.Notes;
        ClosedDamageSessionId = result.ClosedDamageSessionId;
    }
}

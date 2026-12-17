namespace CSVC.Core.DeviceDisposals;

public enum DeviceDisposalEventAction { Created, DraftSaved, Submitted, Returned, Rejected, Approved, Cancelled, ResultsRecorded, Withdrawn }

public sealed class DeviceDisposalEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DisposalId { get; init; }
    public Guid RequestId { get; init; }
    public required string RequestHash { get; init; }
    public DeviceDisposalEventAction Action { get; init; }
    public Guid ActorAccountId { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public DeviceDisposalStatus? FromStatus { get; init; }
    public DeviceDisposalStatus ToStatus { get; init; }
    public int VersionAfter { get; init; }
    public int SubmissionNo { get; init; }
    public string? Reason { get; init; }
    public string? BeforeData { get; init; }
    public required string AfterData { get; init; }
}

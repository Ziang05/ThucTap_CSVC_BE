using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using CSVC.UseCases.Accounts.DTOs;

namespace CSVC.UseCases.DeviceDisposals;

public enum DisposalSortBy { CreatedAt, DisposalCode, UpdatedAt }
public enum DisposalAction { SaveDraft, SubmitDraft, Cancel, ReturnForRevision, Reject, Approve, RecordResults }

public record DisposalPage
{
    [Range(1, 1_000_000)] public int Page { get; init; } = 1;
    [Range(1, 100)] public int PageSize { get; init; } = 20;
}

public sealed record DisposalOptionsQuery : DisposalPage
{
    [MaxLength(200)] public string? Search { get; init; }
}

public sealed record DisposalListQuery : DisposalPage
{
    [MaxLength(200)] public string? Search { get; init; }
    public DeviceDisposalStatus? Status { get; init; }
    [MaxLength(32)] public string? CreatedByAccountCode { get; init; }
    public DateTimeOffset? FromDate { get; init; }
    public DateTimeOffset? ToDate { get; init; }
    public DisposalSortBy SortBy { get; init; } = DisposalSortBy.CreatedAt;
    public SortDirection SortDirection { get; init; } = SortDirection.Desc;
}

public record DisposalSummary(
    string DisposalCode, DeviceDisposalStatus Status, int Version, string? Reason,
    string CreatedByAccountCode, string CreatedByFullName, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? SubmittedAt, DateTimeOffset? ApprovedAt, DateTimeOffset? CompletedAt,
    int ItemCount, int PendingCount, int DisposedCount, int NotPerformedCount);

public sealed record DisposalDetail(
    string DisposalCode, DeviceDisposalStatus Status, int Version, string? Reason,
    string CreatedByAccountCode, string CreatedByFullName, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? SubmittedAt, DateTimeOffset? ApprovedAt, DateTimeOffset? CompletedAt,
    int ItemCount, int PendingCount, int DisposedCount, int NotPerformedCount,
    string? Notes, int SubmissionNo, string? DecisionReference, string? ApprovedByAccountCode,
    string? ApprovedByFullName, DisposalLatestReview? LatestReview, IReadOnlyList<DisposalAction> AllowedActions,
    IReadOnlyList<DisposalItem> Items)
    : DisposalSummary(DisposalCode, Status, Version, Reason, CreatedByAccountCode, CreatedByFullName, CreatedAt,
        UpdatedAt, SubmittedAt, ApprovedAt, CompletedAt, ItemCount, PendingCount, DisposedCount, NotPerformedCount);

public sealed record DisposalLatestReview(DeviceDisposalEventAction Action, string Reason, string ActorAccountCode,
    string ActorFullName, DateTimeOffset OccurredAt, int SubmissionNo);

public sealed record DisposalItem(int LineNo, string DeviceCode, string DeviceName, string DepartmentCode,
    string? AreaCode, DeviceCondition Condition, DeviceDisposalResultStatus ResultStatus, DateTimeOffset? RecordedAt,
    string? RecordedByAccountCode, DateTimeOffset? PerformedAt, string? EvidenceReference,
    string? ResultReason, string? ResultNotes, string? EligibilityCode);

public sealed record DisposalDeviceOption(string DeviceCode, string Name, string Barcode, string? SerialNumber,
    string DepartmentCode, string? AreaCode, DeviceCondition Condition);

public sealed record DisposalEvent(DeviceDisposalEventAction Action, DeviceDisposalStatus? FromStatus,
    DeviceDisposalStatus ToStatus, int VersionAfter, int SubmissionNo, string ActorAccountCode, string ActorFullName,
    DateTimeOffset OccurredAt, string? Reason, JsonElement? BeforeData, JsonElement AfterData);

public abstract record DisposalWriteRequest
{
    [JsonRequired] public Guid RequestId { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateDisposalRequest : DisposalWriteRequest
{
    public string? Reason { get; init; }
    public string? Notes { get; init; }
    [Required, MaxLength(DeviceDisposal.MaxItems)] public required string[] DeviceCodes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record VersionedDisposalRequest : DisposalWriteRequest
{
    [Range(1, int.MaxValue)] public int Version { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveDisposalDraftRequest : VersionedDisposalRequest
{
    public string? Reason { get; init; }
    public string? Notes { get; init; }
    [Required, MaxLength(DeviceDisposal.MaxItems)] public required string[] DeviceCodes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CancelDisposalRequest : VersionedDisposalRequest
{
    public string? Reason { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewDisposalRequest : VersionedDisposalRequest
{
    [Required] public required string Reason { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ApproveDisposalRequest : VersionedDisposalRequest
{
    [Required] public required string DecisionReference { get; init; }
    public string? Notes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordDisposalResultsRequest : VersionedDisposalRequest
{
    [Required, MinLength(1), MaxLength(DeviceDisposal.MaxItems)]
    public required DisposalResultInput[] Items { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DisposalResultInput(
    [property: Required] string DeviceCode,
    DeviceDisposalResultStatus ResultStatus, DateTimeOffset? PerformedAt,
    string? EvidenceReference, string? Reason, string? Notes);

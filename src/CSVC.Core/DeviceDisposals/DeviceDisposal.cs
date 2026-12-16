namespace CSVC.Core.DeviceDisposals;

public enum DeviceDisposalStatus { Draft, PendingApproval, Cancelled, Rejected, Approved, PartiallyProcessed, Completed }

public sealed class DeviceDisposal
{
    public const int MaxItems = 200;
    private readonly List<DeviceDisposalItem> _items = [];

    private DeviceDisposal() { }

    public DeviceDisposal(string disposalCode, Guid createdByAccountId, DateTimeOffset now, string? reason, string? notes)
    {
        DisposalCode = NormalizeText(disposalCode, 32) ?? throw new ArgumentException("Disposal code is required.");
        CreatedByAccountId = createdByAccountId;
        CreatedAt = UpdatedAt = now.ToUniversalTime();
        SetContent(reason, notes);
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public string DisposalCode { get; private set; } = null!;
    public DeviceDisposalStatus Status { get; private set; } = DeviceDisposalStatus.Draft;
    public int Version { get; private set; } = 1;
    public string? Reason { get; private set; }
    public string? Notes { get; private set; }
    public Guid CreatedByAccountId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? SubmittedAt { get; private set; }
    public int SubmissionNo { get; private set; }
    public Guid? ApprovedByAccountId { get; private set; }
    public DateTimeOffset? ApprovedAt { get; private set; }
    public string? DecisionReference { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public IReadOnlyCollection<DeviceDisposalItem> Items => _items;

    public void SaveDraft(string? reason, string? notes, DateTimeOffset now)
    {
        RequireStatus(DeviceDisposalStatus.Draft);
        SetContent(reason, notes);
        MoveTo(DeviceDisposalStatus.Draft, now);
    }

    public void ReplaceDraftItems(IReadOnlyList<DisposalDeviceSnapshot> devices)
    {
        RequireStatus(DeviceDisposalStatus.Draft);
        if (devices.Count > MaxItems || devices.Select(x => x.DeviceId).Distinct().Count() != devices.Count)
            throw new ArgumentException("The draft has too many devices or contains duplicate devices.", nameof(devices));
        var items = devices.Select((device, index) => new DeviceDisposalItem(Id, index + 1, device)).ToArray();
        _items.Clear();
        _items.AddRange(items);
    }

    public void Submit(IReadOnlyDictionary<Guid, DisposalDeviceSnapshot> snapshots, DateTimeOffset now)
    {
        RequireStatus(DeviceDisposalStatus.Draft);
        if (Reason is null || _items.Count == 0)
            throw new InvalidOperationException("A reason and at least one device are required.");
        if (snapshots.Count != _items.Count || _items.Any(item => !snapshots.TryGetValue(item.DeviceId, out var snapshot)
            || snapshot.DeviceId != item.DeviceId))
            throw new ArgumentException("Submission requires a current snapshot for each device.", nameof(snapshots));
        MoveTo(DeviceDisposalStatus.PendingApproval, now);
        foreach (var item in _items)
            item.CaptureSnapshot(snapshots[item.DeviceId]);
        SubmittedAt = UpdatedAt;
        SubmissionNo++;
    }

    public void Cancel(DateTimeOffset now)
    {
        RequireStatus(DeviceDisposalStatus.Draft);
        MoveTo(DeviceDisposalStatus.Cancelled, now);
    }

    public void ReturnForRevision(DateTimeOffset now)
    {
        RequireStatus(DeviceDisposalStatus.PendingApproval);
        MoveTo(DeviceDisposalStatus.Draft, now);
    }

    public void Reject(DateTimeOffset now)
    {
        RequireStatus(DeviceDisposalStatus.PendingApproval);
        MoveTo(DeviceDisposalStatus.Rejected, now);
    }

    public void Approve(Guid accountId, string decisionReference, DateTimeOffset now)
    {
        RequireStatus(DeviceDisposalStatus.PendingApproval);
        var reference = NormalizeText(decisionReference, 100) ?? throw new ArgumentException("Decision reference is required.");
        MoveTo(DeviceDisposalStatus.Approved, now);
        ApprovedByAccountId = accountId;
        ApprovedAt = UpdatedAt;
        DecisionReference = reference;
    }

    public void RecordResults(Guid eventId, Guid actorId, DateTimeOffset now, IReadOnlyList<DisposalLineResult> results)
    {
        if (Status is not (DeviceDisposalStatus.Approved or DeviceDisposalStatus.PartiallyProcessed))
            throw new InvalidOperationException("Only approved disposals can record results.");
        if (results.Count == 0 || results.Select(x => x.DeviceId).Distinct().Count() != results.Count)
            throw new ArgumentException("Results must contain one or more distinct devices.", nameof(results));

        var pending = _items.Where(x => x.ResultStatus == DeviceDisposalResultStatus.Pending).ToDictionary(x => x.DeviceId);
        var changes = results.Select(result =>
        {
            if (!pending.TryGetValue(result.DeviceId, out var item))
                throw new ArgumentException("Each result must target a pending device on the disposal.", nameof(results));
            return (Item: item, Result: result.Normalize(ApprovedAt!.Value, now));
        }).ToArray();

        var complete = pending.Count == changes.Length;
        MoveTo(complete ? DeviceDisposalStatus.Completed : DeviceDisposalStatus.PartiallyProcessed, now);
        foreach (var (item, result) in changes)
            item.RecordResult(eventId, actorId, UpdatedAt, result);
        if (complete)
            CompletedAt = UpdatedAt;
    }

    private void SetContent(string? reason, string? notes)
    {
        var normalizedReason = NormalizeText(reason, 1000);
        var normalizedNotes = NormalizeText(notes, 2000);
        Reason = normalizedReason;
        Notes = normalizedNotes;
    }

    private void RequireStatus(DeviceDisposalStatus status)
    {
        if (Status != status)
            throw new InvalidOperationException($"The disposal must be in state {status}.");
    }

    private void MoveTo(DeviceDisposalStatus status, DateTimeOffset now)
    {
        if (now < UpdatedAt)
            throw new ArgumentOutOfRangeException(nameof(now), "The operation cannot precede the previous update.");
        Status = status;
        UpdatedAt = now.ToUniversalTime();
        Version++;
    }

    internal static string? NormalizeText(string? text, int maximumLength)
    {
        var trimmed = text?.Trim();
        if (trimmed?.Length > maximumLength)
            throw new ArgumentException($"Disposal text cannot exceed {maximumLength} characters.");
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

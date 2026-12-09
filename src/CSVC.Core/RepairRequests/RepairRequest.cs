using CSVC.Core.ServiceOrders;

namespace CSVC.Core.RepairRequests;

public sealed class RepairRequest
{
    public Guid Id { get; set; }
    public required string Code { get; set; }
    public required string Title { get; set; }
    public Guid DepartmentId { get; set; }
    public Guid CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? ClosedById { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? CloseReason { get; set; }
    public int Version { get; set; }
}

public sealed class RepairRequestLine
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RequestId { get; set; }
    public Guid DeviceId { get; set; }
    public required string Description { get; set; }
    public bool Stopped { get; set; }
}

public sealed class RepairRequestAttempt
{
    public Guid Id { get; set; }
    public Guid LineId { get; set; }
    public Guid DamageSessionId { get; set; }
    public Guid OrderId { get; set; }
    public ServiceOrder Order { get; set; } = null!;
    public int Number { get; set; }
}

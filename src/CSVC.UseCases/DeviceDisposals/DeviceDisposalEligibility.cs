using System.Linq.Expressions;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Devices;
using CSVC.UseCases.Exceptions;

namespace CSVC.UseCases.DeviceDisposals;

public sealed class DisposalEligibilityFacts
{
    public Guid DeviceId { get; init; }
    public required string DeviceCode { get; init; }
    public DateTimeOffset? DisposedAt { get; init; }
    public int Quantity { get; init; }
    public DeviceCondition Condition { get; init; }
    public Guid DepartmentId { get; init; }
    public Guid? AreaId { get; init; }
    public bool InEquipmentDepartment { get; init; }
    public bool OperationValid { get; init; }
    public bool ServiceHeld { get; init; }
    public bool ExportGuarded { get; init; }
    public bool DamageSessionStartsLater { get; init; }
}

public sealed class DisposalEligibility
{
    public Guid DeviceId { get; init; }
    public required string DeviceCode { get; init; }
    public bool OperationValid { get; init; }
    public bool ServiceHeld { get; init; }
    public Guid DepartmentId { get; init; }
    public Guid? AreaId { get; init; }
    public DeviceCondition Condition { get; init; }
    public DisposalDeviceBlockReason? BlockReason { get; init; }

    public string? Code => BlockReason switch
    {
        null => null,
        DisposalDeviceBlockReason.Disposed => DeviceDisposalEligibility.Disposed,
        DisposalDeviceBlockReason.HoldLost => DeviceDisposalEligibility.HoldLost,
        DisposalDeviceBlockReason.Held or DisposalDeviceBlockReason.Exported => DeviceDisposalEligibility.Busy,
        _ => DeviceDisposalEligibility.Ineligible
    };

    public string? ForItem(DeviceDisposalItem item, bool compareSnapshot) =>
        Code ?? (compareSnapshot && (DepartmentId != item.DepartmentIdSnapshot || AreaId != item.AreaIdSnapshot
            || Condition != item.ConditionSnapshot) ? DeviceDisposalEligibility.Changed : null);
}

public sealed class DeviceDisposalEligibility(IDeviceDisposalRepository repository, IDeviceReservationPolicy reservations)
{
    public const string Disposed = "DEVICE_DISPOSED";
    public const string Busy = "DEVICE_BUSY";
    public const string HoldLost = "DISPOSAL_HOLD_LOST";
    public const string Ineligible = "DISPOSAL_DEVICE_INELIGIBLE";
    public const string Changed = "DISPOSAL_DEVICE_CHANGED";

    // SQL options, read projections and validation under write locks use the same ordering and conditions.
    public static Expression<Func<DisposalEligibilityFacts, DisposalEligibility>> Classify(bool requiresOwner) =>
        facts => new DisposalEligibility
        {
            DeviceId = facts.DeviceId,
            DeviceCode = facts.DeviceCode,
            OperationValid = facts.OperationValid,
            ServiceHeld = facts.ServiceHeld,
            DepartmentId = facts.DepartmentId,
            AreaId = facts.AreaId,
            Condition = facts.Condition,
            BlockReason = facts.DisposedAt.HasValue ? DisposalDeviceBlockReason.Disposed
                : facts.Quantity != 1 ? DisposalDeviceBlockReason.NotReceived
                : !facts.InEquipmentDepartment ? DisposalDeviceBlockReason.OutsideEquipmentDepartment
                : facts.Condition != DeviceCondition.Good && facts.Condition != DeviceCondition.Damaged ? DisposalDeviceBlockReason.Missing
                : !facts.OperationValid && requiresOwner ? DisposalDeviceBlockReason.HoldLost
                : !facts.OperationValid || facts.ServiceHeld ? DisposalDeviceBlockReason.Held
                : facts.ExportGuarded ? DisposalDeviceBlockReason.Exported
                : facts.DamageSessionStartsLater ? DisposalDeviceBlockReason.FutureDamageSession
                : null
        };

    public async Task RequireAsync(IReadOnlyList<DeviceDisposalItem> items, Guid departmentId, Guid? ownerId,
        DateTimeOffset now, CancellationToken ct)
    {
        var eligibility = await repository.ReadEligibilityAsync(items.Select(x => x.DeviceId).ToArray(), departmentId, ownerId, now, ct);
        foreach (var item in items.OrderBy(x => x.LineNo))
        {
            if (!eligibility.TryGetValue(item.DeviceId, out var result))
                throw new UseCaseException(FailureKind.NotFound, "DEVICE_NOT_FOUND", $"Device {item.DeviceCodeSnapshot} was not found.");
            if (result.Code is null || result.Code == Busy)
            {
                try { reservations.RequireAvailable(result.OperationValid, result.ServiceHeld); }
                catch (UseCaseException ex) when (ex.Code == Busy)
                {
                    throw new UseCaseException(FailureKind.Conflict, Busy, $"Device {result.DeviceCode} is reserved by another operation.");
                }
            }
            if (result.ForItem(item, ownerId.HasValue) is { } code)
                throw new UseCaseException(FailureKind.Conflict, code, $"Device {result.DeviceCode}: {Explain(code)}");
        }
    }

    private static string Explain(string code) => code switch
    {
        Disposed => "already disposed.",
        HoldLost => "the disposal no longer owns the reservation.",
        Changed => "the custody, area or condition changed after submission.",
        Busy => "an external service operation is still open.",
        _ => "the device does not meet the equipment custody, stock or condition requirements."
    };
}

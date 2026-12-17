using CSVC.Core.Accounts;
using CSVC.Core.DeviceDisposals;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Abstractions.Security;
using CSVC.UseCases.Exceptions;
using CSVC.UseCases.Settings;

namespace CSVC.UseCases.DeviceDisposals;

public sealed record DeviceDisposalActor(Guid AccountId, Guid EquipmentDepartmentId, bool IsManager)
{
    public Guid? CreatorScope => IsManager ? null : AccountId;

    public bool CanAct(DisposalAction action, Guid createdBy) => action switch
    {
        DisposalAction.SaveDraft or DisposalAction.SubmitDraft or DisposalAction.Cancel or DisposalAction.Withdraw => !IsManager && createdBy == AccountId,
        DisposalAction.ReturnForRevision or DisposalAction.Reject or DisposalAction.Approve => IsManager,
        DisposalAction.RecordResults => IsManager || createdBy == AccountId,
        _ => false
    };

    public IReadOnlyList<DisposalAction> AllowedActions(DeviceDisposalStatus status, Guid createdBy)
    {
        DisposalAction[] actions = status switch
        {
            DeviceDisposalStatus.Draft => [DisposalAction.SaveDraft, DisposalAction.SubmitDraft, DisposalAction.Cancel],
            DeviceDisposalStatus.PendingApproval => [DisposalAction.Withdraw, DisposalAction.ReturnForRevision, DisposalAction.Reject, DisposalAction.Approve],
            DeviceDisposalStatus.Approved or DeviceDisposalStatus.PartiallyProcessed => [DisposalAction.RecordResults],
            _ => []
        };
        return actions.Where(action => CanAct(action, createdBy)).ToArray();
    }
}

public sealed class DeviceDisposalAccess(ICurrentAccount current, IUnitOfWork uow,
    IEquipmentDepartmentPolicy equipmentDepartment, TimeProvider clock)
{
    public async Task<DeviceDisposalActor> RequireAsync(CancellationToken ct)
    {
        if (current.AccountId is not { } id || current.SessionId is not { } sessionId)
            throw Unauthorized();
        var now = clock.GetUtcNow();
        var account = await uow.Accounts.FirstOrDefaultAsync(x => x.Id == id && !x.IsLock, ct);
        if (account is null || !await uow.AuthSessions.ExistsAsync(
                x => x.Id == sessionId && x.AccountId == id && x.IsActive && x.ExpiresAt > now, ct))
            throw Unauthorized();

        var role = await uow.Roles.GetByIdAsync(account.RoleId, ct);
        if (role?.Code is not (RoleCodes.EquipmentManager or RoleCodes.EquipmentStaff))
            throw Forbidden();
        var profile = await uow.UserProfiles.GetByIdAsync(account.UserProfileId, ct);
        var departmentId = await equipmentDepartment.RequireConfiguredAsync(ct);
        if (profile?.DepartmentId != departmentId)
            throw Forbidden();
        return new(id, departmentId, role.Code == RoleCodes.EquipmentManager);
    }

    public static void RequireStaff(DeviceDisposalActor actor)
    {
        if (actor.IsManager)
            throw Forbidden();
    }

    internal static UseCaseException Forbidden() =>
        new(FailureKind.Forbidden, "DISPOSAL_FORBIDDEN", "This account cannot perform the disposal action.");

    internal static UseCaseException NotFound() =>
        new(FailureKind.NotFound, "DISPOSAL_NOT_FOUND", "The disposal was not found.");

    private static UseCaseException Unauthorized() =>
        new(FailureKind.Unauthorized, "UNAUTHORIZED", "The account session is invalid or expired.");
}

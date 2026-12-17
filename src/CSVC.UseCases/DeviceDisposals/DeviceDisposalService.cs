using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Accounts.DTOs;
using CSVC.UseCases.Common;
using CSVC.UseCases.Exceptions;

namespace CSVC.UseCases.DeviceDisposals;

public sealed partial class DeviceDisposalService(IDeviceDisposalRepository repository,
    DeviceDisposalAccess access, TimeProvider clock, DeviceDisposalWrite writer,
    IInventoryTransaction transaction, IUnitOfWork uow, DeviceDisposalEligibility eligibility) : IDeviceDisposalService
{
    public async Task<PagedResult<DisposalSummary>> ListAsync(DisposalListQuery query, CancellationToken ct)
    {
        var actor = await access.RequireAsync(ct);
        RequirePage(query);
        if (query.Search?.Length > 200 || query.CreatedByAccountCode?.Length > 32
            || query.Status.HasValue && !Enum.IsDefined(query.Status.Value)
            || !Enum.IsDefined(query.SortBy) || !Enum.IsDefined<SortDirection>(query.SortDirection)
            || query.FromDate >= query.ToDate)
            throw Invalid();
        return await repository.ListAsync(query, actor.CreatorScope, ct);
    }

    public async Task<DisposalDetail> DetailAsync(string code, CancellationToken ct)
    {
        var actor = await access.RequireAsync(ct);
        return await repository.DetailAsync(NormalizeCode(code), actor, ct) ?? throw DeviceDisposalAccess.NotFound();
    }

    public async Task<PagedResult<DisposalEvent>> HistoryAsync(string code, DisposalPage query, CancellationToken ct)
    {
        var actor = await access.RequireAsync(ct);
        RequirePage(query);
        return await repository.HistoryAsync(NormalizeCode(code), query, actor.CreatorScope, ct)
            ?? throw DeviceDisposalAccess.NotFound();
    }

    public async Task<PagedResult<DisposalDeviceOption>> OptionsAsync(DisposalOptionsQuery query, CancellationToken ct)
    {
        var actor = await access.RequireAsync(ct);
        DeviceDisposalAccess.RequireStaff(actor);
        RequirePage(query);
        if (query.Search?.Length > 200 || query.CategoryCode?.Length > 64 || query.AreaCode?.Length > 64 || query.DepartmentCode?.Length > 64
            || query.Condition.HasValue && !Enum.IsDefined(query.Condition.Value)
            || !Enum.IsDefined(query.SortBy) || !Enum.IsDefined(query.SortDirection))
            throw Invalid();
        return await repository.OptionsAsync(query, actor.EquipmentDepartmentId, clock.GetUtcNow(), ct);
    }

    internal static string NormalizeCode(string? code)
    {
        var normalized = code?.Trim().ToUpperInvariant();
        return normalized is { Length: >= 1 and <= 32 } ? normalized : throw Invalid();
    }

    private static void RequirePage(DisposalPage query)
    {
        if (query.Page is < 1 or > 1_000_000 || query.PageSize is < 1 or > 100)
            throw Invalid();
    }

    internal static UseCaseException Invalid(string code = "INVALID_REQUEST") =>
        new(FailureKind.Validation, code, "The disposal request contains invalid data.");
}

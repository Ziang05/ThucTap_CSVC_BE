using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using CSVC.Infrastructure.Persistence;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Abstractions.Security;
using CSVC.UseCases.DeviceDisposals;
using CSVC.UseCases.Exceptions;
using CSVC.UseCases.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace CSVC.API.Tests;

public sealed class DeviceDisposalFoundationTests
{
    [PostgreSqlFact]
    public async Task Scoped_projections_and_picker_execute_in_postgres_together_with_atomic_request_replay()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        await using var scope = fixture.Host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<CsvcDbContext>();
        var repository = services.GetRequiredService<IDeviceDisposalRepository>();
        var staff = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_STAFF");
        var manager = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_MANAGER");
        var staffSession = await db.AuthSessions.FirstAsync(x => x.AccountId == staff.Id);
        var managerSession = await db.AuthSessions.FirstAsync(x => x.AccountId == manager.Id);
        var now = fixture.Host.Clock.GetUtcNow();
        var uow = services.GetRequiredService<IUnitOfWork>();
        var transaction = services.GetRequiredService<IInventoryTransaction>();
        var staffAccess = Access(staff.Id, staffSession.Id);
        var managerAccess = Access(manager.Id, managerSession.Id);
        var writer = new DeviceDisposalWrite(transaction, repository, staffAccess,
            services.GetRequiredService<IBusinessCodeGenerator>(), fixture.Host.Clock);
        var reader = new DeviceDisposalService(repository, staffAccess, fixture.Host.Clock, writer, transaction, uow, services.GetRequiredService<DeviceDisposalEligibility>());

        var stored = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001");
        var busy = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-002");
        db.DeviceOperationHolds.Add(new DeviceOperationHold
        {
            DeviceId = busy.Id, DeviceCode = busy.DeviceCode, OperationKind = DeviceOperationKind.Loan,
            OperationId = Guid.NewGuid(), HeldAt = now
        });
        await db.SaveChangesAsync();

        var duplicateHold = await transaction.ExecuteAsync(token => uow.DeviceOperationHolds.TryAcquireAsync(
            new DeviceOperationHold
            {
                DeviceId = busy.Id, DeviceCode = "TB-ALTERNATE", OperationKind = DeviceOperationKind.Disposal,
                OperationId = Guid.NewGuid(), HeldAt = now
            }, token), default);
        Assert.False(duplicateHold);

        var actor = await staffAccess.RequireAsync(default);
        var managerActor = await managerAccess.RequireAsync(default);
        var managerReader = new DeviceDisposalService(repository, managerAccess, fixture.Host.Clock, writer, transaction, uow, services.GetRequiredService<DeviceDisposalEligibility>());
        var forbidden = await Assert.ThrowsAsync<UseCaseException>(() => managerReader.OptionsAsync(new(), default));
        Assert.Equal("DISPOSAL_FORBIDDEN", forbidden.Code);
        var options = await reader.OptionsAsync(new() { Search = "tb-role", PageSize = 1 }, default);
        Assert.Equal(3, options.TotalCount);
        Assert.Equal(stored.DeviceCode, Assert.Single(options.Items).DeviceCode);
        var blocked = await reader.OptionsAsync(new() { Selectable = false, Search = busy.DeviceCode }, default);
        Assert.Equal(DisposalDeviceBlockReason.Held, Assert.Single(blocked.Items).BlockReason);
        Assert.Empty((await reader.OptionsAsync(new() { Search = "%" }, default)).Items);
        var eligibility = await repository.ReadEligibilityAsync([stored.Id, busy.Id], actor.EquipmentDepartmentId, null, now, default);
        Assert.Null(eligibility[stored.Id].Code);
        Assert.Equal(DeviceDisposalEligibility.Busy, eligibility[busy.Id].Code);

        var request = new CreateDisposalRequest { RequestId = Guid.NewGuid(), Reason = "  Hư cũ  ", DeviceCodes = [" tb-role-001 "] };
        var code = await writer.CreateAsync(request, (draft, _, payload, _) =>
        {
            Assert.Equal(new[] { stored.DeviceCode }, payload.DeviceCodes);
            draft.ReplaceDraftItems([new(stored.Id, stored.DeviceCode, stored.Name, stored.DepartmentId, "PB_TEST", null, null, stored.Condition)]);
            return Task.CompletedTask;
        }, default);
        Assert.StartsWith("TL-", code);
        Assert.Equal(code, await writer.CreateAsync(request with { Reason = "Hư cũ", DeviceCodes = [stored.DeviceCode] },
            (_, _, _, _) => throw new InvalidOperationException("Replay must not invoke the command."), default));
        var conflict = await Assert.ThrowsAsync<UseCaseException>(() => writer.CreateAsync(request with { DeviceCodes = [] },
            (_, _, _, _) => Task.CompletedTask, default));
        Assert.Equal("IDEMPOTENCY_CONFLICT", conflict.Code);

        var alternateScope = actor with { AccountId = Guid.NewGuid() };
        Assert.Equal(0, (await repository.ListAsync(new() { Search = "device 1" }, alternateScope.CreatorScope, default)).TotalCount);
        Assert.Null(await repository.DetailAsync(code, alternateScope, default));
        Assert.Null(await repository.HistoryAsync(code, new(), alternateScope.CreatorScope, default));
        Assert.Single((await repository.ListAsync(new() { Search = "device 1" }, managerActor.CreatorScope, default)).Items);
        var detail = await reader.DetailAsync(code, default);
        Assert.Equal("Hư cũ", detail.Reason);
        Assert.Equal(stored.DeviceCode, Assert.Single(detail.Items).DeviceCode);
        Assert.Contains(DisposalAction.Cancel, detail.AllowedActions);
        Assert.Empty((await repository.DetailAsync(code, managerActor, default))!.AllowedActions);

        var cancel = new CancelDisposalRequest { RequestId = Guid.NewGuid(), Version = 1, Reason = "  Dừng  " };
        await writer.ChangeAsync(code, DisposalAction.Cancel, cancel, (draft, _, payload, _, at, _) =>
        {
            var before = DisposalAuditData.From(draft);
            draft.Cancel(at);
            return Task.FromResult(new DisposalAuditChange(before, DisposalAuditData.From(draft), payload.Reason));
        }, default);
        await writer.ChangeAsync(code, DisposalAction.Cancel, cancel,
            (_, _, _, _, _, _) => throw new InvalidOperationException("Replay must precede version and state checks."), default);
        var history = await reader.HistoryAsync(code, new(), default);
        Assert.Equal(new[] { 2, 1 }, history.Items.Select(x => x.VersionAfter));
        Assert.Equal("Dừng", history.Items[0].Reason);
        Assert.Equal("Cancelled", history.Items[0].AfterData.GetProperty("status").GetString());

        DeviceDisposalAccess Access(Guid accountId, Guid sessionId) =>
            new(new Current(accountId, sessionId), uow, services.GetRequiredService<IEquipmentDepartmentPolicy>(), fixture.Host.Clock);
    }

    [PostgreSqlFact]
    public async Task Disposal_migration_preserves_legacy_stock_and_enforces_lifecycle_and_result_constraints()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        await fixture.InDb(async db =>
        {
            var stock = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001");
            stock.Quantity = 0;
            await db.SaveChangesAsync();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261210124955_MultipleRepairTaskAssignees");
            await migrator.MigrateAsync();
            db.ChangeTracker.Clear();

            stock = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001");
            Assert.Null(stock.DisposedAt);
            Assert.Equal(0, stock.Quantity);
            Assert.Equal(DeviceUseState.Unspecified, stock.UseState);
            var device = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-002");
            var now = fixture.Host.Clock.GetUtcNow();
            var actor = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_STAFF");
            var draft = new DeviceDisposal("TL-20261216-9999", actor.Id, now, "Hỏng", null);
            var snapshot = new DisposalDeviceSnapshot(device.Id, device.DeviceCode, device.Name, device.DepartmentId,
                "PB_TEST", null, null, device.Condition);
            draft.ReplaceDraftItems([snapshot]);
            draft.Submit(new Dictionary<Guid, DisposalDeviceSnapshot> { [device.Id] = snapshot }, now);
            draft.Approve(actor.Id, "QD-1", now);
            var eventId = Guid.NewGuid();
            draft.RecordResults(eventId, actor.Id, now,
                [new(device.Id, DeviceDisposalResultStatus.Disposed, now, "BB-1", null, null)]);
            var originalVersion = device.Version;
            device.MarkDisposed(now);
            db.AddRange(draft, new DeviceDisposalEvent
            {
                Id = eventId, DisposalId = draft.Id, RequestId = Guid.NewGuid(), RequestHash = new string('A', 64),
                Action = DeviceDisposalEventAction.ResultsRecorded, ActorAccountId = actor.Id, OccurredAt = now,
                FromStatus = DeviceDisposalStatus.Approved, ToStatus = draft.Status, VersionAfter = draft.Version,
                SubmissionNo = draft.SubmissionNo, BeforeData = "{}", AfterData = "{}"
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            Assert.Equal(DeviceDisposalStatus.Completed, (await db.DeviceDisposals.SingleAsync()).Status);
            Assert.Equal(eventId, (await db.DeviceDisposalItems.SingleAsync()).ResultEventId);
            device = await db.Devices.SingleAsync(x => x.Id == device.Id);
            Assert.NotNull(device.DisposedAt);
            Assert.Equal(originalVersion + 1, device.Version);
            Assert.Equal(0, device.Quantity);
            device.Quantity = 1;
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE device_disposal_items SET result_event_id = NULL WHERE disposal_id = {draft.Id}"));
        });
    }

    private sealed record Current(Guid? AccountId, Guid? SessionId) : ICurrentAccount;
}

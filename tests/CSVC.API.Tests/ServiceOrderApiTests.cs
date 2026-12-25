using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSVC.Core.Accounts;
using CSVC.Core.Common;
using CSVC.Core.DeviceCategories;
using CSVC.Core.Devices;
using CSVC.Core.ServiceOrders;
using CSVC.Infrastructure.Persistence;
using CSVC.UseCases.ServiceOrders.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CSVC.API.Tests;

public sealed class ServiceOrderApiTests
{
    private const string Root = "/api/v1/service-orders";
    private const string Exports = "/api/v1/export-slips";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    [PostgreSqlFact]
    public async Task Create_only_source_is_idempotent_and_rejects_nested_legacy_exports()
    {
        await using var f = await Fixture.CreateAsync(); var request = f.Request();
        var a = await f.CreateOrder(request); var b = await f.CreateOrder(request);
        Assert.Equal(a.DisplayCode, b.DisplayCode); Assert.Empty(a.ExportSlips);
        await f.InDb(async db => { Assert.Empty(await db.ExportSlips.ToListAsync()); Assert.Empty(await db.Set<ServiceOrderDeviceHold>().ToListAsync()); });
        await Expect(await f.Staff.PostAsJsonAsync(Root, new { requestId = Guid.NewGuid(), items = request.Items, exportSlips = new object[0] }, Json), HttpStatusCode.BadRequest);
        await Expect(await f.Staff.PostAsJsonAsync(Root, new CreateServiceOrderRequest { RequestId = request.RequestId, Items = request.Items, Notes = "Changed" }, Json), HttpStatusCode.Conflict, "IDEMPOTENCY_CONFLICT");
        await Expect(await f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(a.DisplayCode), Json), HttpStatusCode.Conflict);
    }

    [PostgreSqlTheory]
    [InlineData(ServiceOrderType.Maintenance)]
    [InlineData(ServiceOrderType.Repair)]
    public async Task Only_the_creator_can_edit_and_publish_a_private_order(ServiceOrderType type)
    {
        await using var f = await Fixture.CreateAsync();
        var request = f.Request(type);
        var draft = await f.CreateOrder(request, publish: false);
        var route = Root + "/" + draft.DisplayCode;
        Assert.Equal(ServiceWorkflowStatus.Created, draft.Status);
        Assert.Single((await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceOrderDto>>(
            Root + "?status=Created", Json))!.Items);
        Assert.Empty((await f.Manager.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceOrderDto>>(
            Root + "?status=Created", Json))!.Items);
        await Expect(await f.Manager.GetAsync(route), HttpStatusCode.NotFound);
        await Expect(await f.Manager.GetAsync(route + "/history"), HttpStatusCode.NotFound);

        var version = draft.Version;
        var edit = new EditServiceOrderDraftRequest
        {
            RequestId = Guid.NewGuid(), Version = version, Notes = "Updated notes", Items = [request.Items[1], request.Items[0]]
        };
        var early = new ServiceTransitionRequest { RequestId = Guid.NewGuid(), Version = version };
        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", early, Json), HttpStatusCode.NotFound);
        await Expect(await f.Manager.PostAsJsonAsync(route + "/submit-draft", early, Json), HttpStatusCode.NotFound);
        await Expect(await f.Manager.PutAsJsonAsync(route + "/draft", edit, Json), HttpStatusCode.NotFound);

        await Expect(await f.Staff.PutAsJsonAsync(route + "/draft", edit, Json), HttpStatusCode.OK);
        await Expect(await f.Staff.PutAsJsonAsync(route + "/draft", edit, Json), HttpStatusCode.OK);
        var updated = await f.GetOrder(draft.DisplayCode);
        Assert.Equal(ServiceWorkflowStatus.Created, updated.Status);
        Assert.Equal(version + 1, updated.Version);
        Assert.Equal(edit.Notes, updated.Notes);
        Assert.Equal(edit.Items.Select(item => item.DeviceCode), updated.Items.Select(item => item.DeviceCode));
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", early, Json), HttpStatusCode.Conflict, "VERSION_CONFLICT");

        var submit = new ServiceTransitionRequest { RequestId = Guid.NewGuid(), Version = updated.Version };
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", submit, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", submit, Json), HttpStatusCode.NoContent);
        var published = await f.Manager.GetFromJsonAsync<ServiceOrderDto>(route, Json);
        Assert.Equal(ServiceWorkflowStatus.PendingApproval, published!.Status);
        Assert.Equal(updated.Version + 1, published.Version);
        await f.InDb(async db => Assert.Empty(await db.Set<ServiceOrderDeviceHold>().ToListAsync()));
        await f.Approve(draft.DisplayCode, new() { RequestId = Guid.NewGuid(), Version = published.Version });
    }

    [PostgreSqlTheory]
    [InlineData(ServiceOrderType.Maintenance, false)]
    [InlineData(ServiceOrderType.Repair, true)]
    public async Task Pending_order_can_be_revised_and_resubmitted_after_a_device_is_held(ServiceOrderType type, bool returned)
    {
        await using var f = await Fixture.CreateAsync();
        var request = f.Request(type);
        var order = await f.CreateOrder(request);
        var route = Root + "/" + order.DisplayCode;
        var transition = new ServiceTransitionRequest { RequestId = Guid.NewGuid(), Version = order.Version };
        var revision = new ReturnServiceOrderRequest { RequestId = Guid.NewGuid(), Version = order.Version, Reason = "Device reserved by another order" };
        await Expect(await f.Manager.PostAsJsonAsync(route + "/withdraw", transition, Json), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/return-for-revision", revision, Json), HttpStatusCode.Forbidden);

        var holdingRequest = f.Request(ServiceOrderType.Repair);
        var holdingOrder = await f.CreateOrder(new()
        {
            RequestId = Guid.NewGuid(), OrderType = holdingRequest.OrderType, Items = [holdingRequest.Items[0]]
        });
        await f.Approve(holdingOrder.DisplayCode);
        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", transition, Json), HttpStatusCode.Conflict, "DEVICE_BUSY");

        if (returned)
        {
            await Expect(await f.Manager.PostAsJsonAsync(route + "/return-for-revision", new ReturnServiceOrderRequest
            {
                RequestId = Guid.NewGuid(), Version = order.Version, Reason = " "
            }, Json), HttpStatusCode.BadRequest);
            await Expect(await f.Manager.PostAsJsonAsync(route + "/return-for-revision", revision, Json), HttpStatusCode.NoContent);
            await Expect(await f.Manager.PostAsJsonAsync(route + "/return-for-revision", revision, Json), HttpStatusCode.NoContent);
        }
        else
        {
            await Expect(await f.Staff.PostAsJsonAsync(route + "/withdraw", transition, Json), HttpStatusCode.NoContent);
            await Expect(await f.Staff.PostAsJsonAsync(route + "/withdraw", transition, Json), HttpStatusCode.NoContent);
        }

        var draft = await f.GetOrder(order.DisplayCode);
        Assert.Equal(ServiceWorkflowStatus.Created, draft.Status);
        Assert.Equal(order.Version + 1, draft.Version);
        Assert.Equal(request.Items[0].DeviceCode, Assert.Single(draft.Items, item => item.HeldByAnotherOrder == true).DeviceCode);
        await Expect(await f.Manager.GetAsync(route), HttpStatusCode.NotFound);
        var audit = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceHistoryDto>>(route + "/history", Json);
        var entry = Assert.Single(audit!.Items, item => item.ActionCode == (returned ? "DRAFT_RETURNED" : "DRAFT_WITHDRAWN"));
        using var after = JsonDocument.Parse(entry.AfterData!);
        Assert.Equal(returned, after.RootElement.TryGetProperty("revisionReason", out var savedReason));
        if (returned) Assert.Equal(revision.Reason, savedReason.GetString());

        var edit = new EditServiceOrderDraftRequest { RequestId = Guid.NewGuid(), Version = draft.Version, Items = [request.Items[1]] };
        await Expect(await f.Staff.PutAsJsonAsync(route + "/draft", edit, Json), HttpStatusCode.OK);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft",
            new ServiceTransitionRequest { RequestId = Guid.NewGuid(), Version = draft.Version + 1 }, Json), HttpStatusCode.NoContent);
        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", transition, Json), HttpStatusCode.Conflict, "VERSION_CONFLICT");
        await f.Approve(order.DisplayCode);
        var approved = await f.GetOrder(order.DisplayCode);
        Assert.Equal(ServiceWorkflowStatus.InProgress, approved.Status);
        Assert.Equal(request.Items[1].DeviceCode, Assert.Single(approved.Items).DeviceCode);
    }

    [PostgreSqlFact]
    public async Task Draft_detail_marks_only_devices_held_by_another_order()
    {
        await using var f = await Fixture.CreateAsync();
        var draft = await f.CreateOrder(publish: false);
        Assert.All((await f.GetOrder(draft.DisplayCode)).Items, item => Assert.False(item.HeldByAnotherOrder));

        var request = f.Request(ServiceOrderType.Repair);
        var holdingOrder = await f.CreateOrder(new()
        {
            RequestId = Guid.NewGuid(), OrderType = request.OrderType, Items = [request.Items[0]]
        });
        await f.Approve(holdingOrder.DisplayCode);

        var refreshed = await f.GetOrder(draft.DisplayCode);
        Assert.Equal(request.Items[0].DeviceCode, Assert.Single(refreshed.Items, item => item.HeldByAnotherOrder == true).DeviceCode);
        Assert.All((await f.GetOrder(holdingOrder.DisplayCode)).Items, item => Assert.Null(item.HeldByAnotherOrder));
    }

    [PostgreSqlFact]
    public async Task Canceling_a_draft_keeps_it_private()
    {
        await using var f = await Fixture.CreateAsync();
        var draft = await f.CreateOrder(publish: false);
        var route = Root + "/" + draft.DisplayCode;
        var cancel = new CancelServiceOrderRequest { RequestId = Guid.NewGuid(), Version = draft.Version, Reason = "No longer needed" };
        await Expect(await f.Manager.PostAsJsonAsync(route + "/cancel", cancel, Json), HttpStatusCode.NotFound);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/cancel", cancel, Json), HttpStatusCode.NoContent);
        Assert.Equal(ServiceWorkflowStatus.Canceled, (await f.GetOrder(draft.DisplayCode)).Status);
        await Expect(await f.Manager.GetAsync(route), HttpStatusCode.NotFound);
        Assert.Empty((await f.Manager.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceOrderDto>>(
            Root + "?status=Canceled", Json))!.Items);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft",
            new ServiceTransitionRequest { RequestId = Guid.NewGuid() }, Json), HttpStatusCode.Conflict, "INVALID_WORKFLOW_TRANSITION");
    }

    [PostgreSqlFact]
    public async Task Approval_acquires_owned_holds_with_actor_time_and_retries_once()
    {
        await using var f = await Fixture.CreateAsync(); var order = await f.CreateOrder();
        var request = new ServiceTransitionRequest { RequestId = Guid.NewGuid(), Version = order.Version };
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/approve", request, Json), HttpStatusCode.Forbidden);
        await f.Approve(order.DisplayCode, request); await f.Approve(order.DisplayCode, request);
        await f.InDb(async db =>
        {
            var source = await db.ServiceOrders.SingleAsync(); var holds = await db.Set<ServiceOrderDeviceHold>().ToListAsync();
            Assert.Equal(3, holds.Count); Assert.All(holds, h => { Assert.Equal(source.ApprovedByAccountId, h.HeldByAccountId); Assert.Equal(source.ApprovedAt, h.HeldAt); Assert.Equal(source.Id, h.ServiceOrderId); });
            Assert.Empty(await db.DeviceOperationHolds.ToListAsync()); Assert.Equal(3, await db.ServiceOrderHistories.CountAsync(h => h.ActionCode == "HOLD_ACQUIRED"));
            Assert.Empty(await db.ExportSlips.ToListAsync());
        });
    }

    [PostgreSqlFact]
    public async Task Competing_source_approvals_have_one_winner_and_no_partial_hold_set()
    {
        await using var f = await Fixture.CreateAsync(); var a = await f.CreateOrder(); var b = await f.CreateOrder();
        var responses = await Task.WhenAll(new[] { a, b }.Select(o => f.Manager.PostAsJsonAsync(Root + "/" + o.DisplayCode + "/approve", new ServiceTransitionRequest { RequestId = Guid.NewGuid(), Version = o.Version }, Json)));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.NoContent); Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        await f.InDb(async db => { Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync()); Assert.Equal(3, await db.ServiceOrderItems.CountAsync(i => i.ExecutionStatus == null)); });
        foreach (var response in responses) response.Dispose();
    }

    [PostgreSqlFact]
    public async Task Existing_operation_hold_blocks_service_and_rolls_back_all_items()
    {
        await using var f = await Fixture.CreateAsync(); var order = await f.CreateOrder();
        await f.InDb(async db => { var d = await db.Devices.SingleAsync(d => d.DeviceCode == "TB_SERVICE_3"); db.DeviceOperationHolds.Add(new() { DeviceId = d.Id, DeviceCode = d.DeviceCode, OperationKind = DeviceOperationKind.ServiceOrder, OperationId = Guid.NewGuid(), HeldAt = f.Host.Clock.GetUtcNow() }); await db.SaveChangesAsync(); });
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/approve", new ServiceTransitionRequest { RequestId = Guid.NewGuid() }, Json), HttpStatusCode.Conflict, "DEVICE_BUSY");
        await f.InDb(async db => { Assert.Empty(await db.Set<ServiceOrderDeviceHold>().ToListAsync()); Assert.All(await db.ServiceOrderItems.ToListAsync(), i => Assert.Null(i.ExecutionStatus)); });
    }

    [PostgreSqlFact]
    public async Task Unchanged_legacy_writer_does_not_check_new_hold_characterizes_out_of_scope_gap()
    {
        await using var f = await Fixture.CreateAsync(); var order = await f.CreateOrder(); await f.Approve(order.DisplayCode);
        await f.InDb(async db => { var d = await db.Devices.SingleAsync(d => d.DeviceCode == "TB_SERVICE_2"); db.DeviceOperationHolds.Add(new() { DeviceId = d.Id, DeviceCode = d.DeviceCode, OperationKind = DeviceOperationKind.ServiceOrder, OperationId = Guid.NewGuid(), HeldAt = f.Host.Clock.GetUtcNow() }); await db.SaveChangesAsync(); Assert.True(await db.Set<ServiceOrderDeviceHold>().AnyAsync(h => h.DeviceId == d.Id)); });
        await Expect(await f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(order.DisplayCode), Json), HttpStatusCode.Conflict, "DEVICE_BUSY");
    }

    [PostgreSqlTheory]
    [InlineData("SERVICE_CREATED")]
    [InlineData("SERVICE_APPROVED")]
    [InlineData("HOLD_ACQUIRED")]
    public async Task Source_and_hold_audit_failure_rolls_back_atomically(string action)
    {
        await using var f = await Fixture.CreateAsync(); ServiceOrderDto? order = null;
        if (action != "SERVICE_CREATED") order = await f.CreateOrder(); f.Host.Failures.FailNextServiceAction = action;
        var response = action == "SERVICE_CREATED" ? await f.Staff.PostAsJsonAsync(Root, f.Request(), Json) : await f.Manager.PostAsJsonAsync(Root + "/" + order!.DisplayCode + "/approve", new ServiceTransitionRequest { RequestId = Guid.NewGuid() }, Json);
        await Expect(response, HttpStatusCode.ServiceUnavailable);
        await f.InDb(async db => { Assert.Empty(await db.Set<ServiceOrderDeviceHold>().ToListAsync()); Assert.All(await db.ServiceOrderItems.ToListAsync(), i => Assert.Null(i.ExecutionStatus)); });
    }

    [PostgreSqlFact]
    public async Task Source_cancel_is_creator_only_and_does_not_create_child_documents()
    {
        await using var f = await Fixture.CreateAsync(); var order = await f.CreateOrder(); var r = new CancelServiceOrderRequest { RequestId = Guid.NewGuid(), Reason = "Not needed" };
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/cancel", r, Json), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/cancel", r, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/cancel", r, Json), HttpStatusCode.NoContent);
        Assert.Equal(ServiceWorkflowStatus.Canceled, (await f.GetOrder(order.DisplayCode)).Status);
    }

    [PostgreSqlTheory]
    [InlineData(ServiceOrderType.Maintenance)]
    [InlineData(ServiceOrderType.Repair)]
    public async Task Export_requires_authorized_external_source_and_records_direct_department_handover(ServiceOrderType type)
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(f.Request(type));
        await Expect(await f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(order.DisplayCode, [2]), Json),
            HttpStatusCode.Conflict, "EXPORT_SOURCE_NOT_APPROVED");
        await f.Approve(order.DisplayCode);
        await Expect(await f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(order.DisplayCode, [1]), Json), HttpStatusCode.Conflict);
        await Expect(await f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(order.DisplayCode, [2, 2]), Json), HttpStatusCode.BadRequest);

        var other = new CSVC.Core.Departments.Department { Code = "PB_OTHER_V9", Name = "Other" };
        await f.InDb(async db =>
        {
            db.Add(other);
            var device = await db.Devices.SingleAsync(d => d.DeviceCode == "TB_SERVICE_2");
            device.DepartmentId = other.Id;
            await db.SaveChangesAsync();
        });
        var export = await f.CreateExport(order.DisplayCode, [2, 3]);
        Assert.Equal(ServiceWorkflowStatus.Completed, export.Status);
        Assert.Null(export.ApprovedAt);
        Assert.Null(export.ApprovedByAccountCode);

        Assert.Equal(export.CreatedAt, export.CompletedAt);
        Assert.Equal(export.CreatedAt, export.PlannedExportAt);
        Assert.Equal(2, export.Items.Count);
        Assert.All(export.Items, item =>
        {
            Assert.Equal(ExportResult.Success, item.Result);
            Assert.Equal(ExportGuardState.AwaitingReturn, item.GuardState);
            Assert.Equal(export.CreatedAt, item.ResultRecordedAt);
            Assert.Equal("TK_STAFF", item.ResultRecordedByAccountCode);
            Assert.Equal(export.FacilityName, item.RecipientName);
        });
        var createdAt = Uri.EscapeDataString(export.CreatedAt.ToString("O"));
        var matches = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ExportSlipDto>>(
            Exports + $"?createdFrom={createdAt}&createdTo={createdAt}", Json);
        Assert.Equal(export.DisplayCode, Assert.Single(matches!.Items).DisplayCode);
        await f.InDb(async db =>
        {
            Assert.Equal(other.Id, (await db.Devices.SingleAsync(d => d.DeviceCode == "TB_SERVICE_2")).DepartmentId);
            Assert.Equal(2, await db.Set<ExportDeviceGuard>().CountAsync());
            Assert.All(await db.ExportHistories.ToListAsync(), audit => Assert.Equal(export.CreatedAt, audit.OccurredAt));
            Assert.False(await db.ExportHistories.AnyAsync(h => h.ActionCode == "APPROVE"));
        });
    }

    [PostgreSqlFact]
    public async Task Export_edit_diffs_guards_preserves_survivors_and_retries_historical_keys()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode); var e = await f.SeedPendingExport(o.DisplayCode, [2]);
        Guid retained = Guid.Empty; await f.InDb(async db => retained = (await db.Set<ExportDeviceGuard>().SingleAsync()).ExportSlipItemId);
        var edit = new EditExportSlipRequest { RequestId = Guid.NewGuid(), Version = e.Version, FacilityCode = "NCC_WORKSHOP_B", ItemNos = [2, 3], Notes = "Changed" };
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + e.DisplayCode, edit, Json), HttpStatusCode.NoContent);
        e = await f.GetExport(e.DisplayCode);
        var next = new EditExportSlipRequest { RequestId = Guid.NewGuid(), Version = e.Version, FacilityCode = "NCC_WORKSHOP_C", ItemNos = [3] };
        await Expect(await f.Manager.PutAsJsonAsync(Exports + "/" + e.DisplayCode, next, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + e.DisplayCode, edit, Json), HttpStatusCode.NoContent);
        Assert.Equal("Workshop C", (await f.GetExport(e.DisplayCode)).FacilityName);
        await f.InDb(async db => { Assert.Single(await db.Set<ExportDeviceGuard>().ToListAsync()); Assert.False(await db.Set<ExportDeviceGuard>().AnyAsync(g => g.ExportSlipItemId == retained)); Assert.Equal(2, await db.ExportHistories.CountAsync(h => h.ActionCode == "EDIT")); });
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + e.DisplayCode, new { requestId = Guid.NewGuid(), version = e.Version, facilityName = "Other", itemNos = new[] { 3 }, serviceOrderCode = "SC_OTHER" }), HttpStatusCode.BadRequest);
    }

    [PostgreSqlFact]
    public async Task Export_requires_existing_active_supplier_and_stores_its_id_and_server_snapshots()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(); await f.Approve(order.DisplayCode);
        await f.InDb(async db => { (await db.Suppliers.SingleAsync(x => x.DisplayCode == "NCC_WORKSHOP_C")).Status = EntityStatus.Locked; await db.SaveChangesAsync(); });
        foreach (var code in new[] { "NCC_UNKNOWN", "NCC_WORKSHOP_C" })
            await Expect(await f.Staff.PostAsJsonAsync(Exports, new CreateExportSlipRequest
            {
                RequestId = Guid.NewGuid(), ServiceOrderCode = order.DisplayCode, FacilityCode = code, ItemNos = [2]
            }, Json), code == "NCC_UNKNOWN" ? HttpStatusCode.NotFound : HttpStatusCode.Conflict,
                code == "NCC_UNKNOWN" ? "SUPPLIER_NOT_FOUND" : "SUPPLIER_UNAVAILABLE");
        await Expect(await f.Staff.PostAsJsonAsync(Exports, new
        {
            requestId = Guid.NewGuid(), serviceOrderCode = order.DisplayCode, facilityCode = "NCC_WORKSHOP_A",
            facilityName = "Forged name", facilityAddress = "Forged address", facilityId = Guid.NewGuid(), itemNos = new[] { 2 }
        }, Json), HttpStatusCode.BadRequest);
        await f.InDb(async db => { Assert.Empty(await db.ExportSlips.ToListAsync()); Assert.Empty(await db.Set<ExportDeviceGuard>().ToListAsync()); });
        var request = new CreateExportSlipRequest { RequestId = Guid.NewGuid(), ServiceOrderCode = order.DisplayCode, FacilityCode = " ncc_workshop_a ", ItemNos = [2] };
        using var response = await f.Staff.PostAsJsonAsync(Exports, request, Json);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var export = (await response.Content.ReadFromJsonAsync<ExportSlipDto>(Json))!;
        Assert.Equal("NCC_WORKSHOP_A", export.FacilityCode); Assert.Equal("Workshop", export.FacilityName);
        Assert.Equal("Address A", export.FacilityAddress); Assert.Contains("workshopa@example.test", export.FacilityContact!);
        await f.InDb(async db =>
        {
            var supplier = await db.Suppliers.SingleAsync(x => x.DisplayCode == "NCC_WORKSHOP_A");
            Assert.Equal(supplier.Id, (await db.ExportSlips.SingleAsync()).FacilityId);
            supplier.Name = "Renamed workshop"; supplier.Address = "New catalogue address"; supplier.Status = EntityStatus.Locked;
            await db.SaveChangesAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE export_slips SET facility_id={Guid.NewGuid()} WHERE display_code={export.DisplayCode}"));
            Assert.Equal("ck_v9_export_pending", error.ConstraintName);
            var deleteError = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM suppliers WHERE id={supplier.Id}"));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, deleteError.SqlState);
            Assert.Equal("FK_export_slips_suppliers_facility_id", deleteError.ConstraintName);
        });
        var detail = await f.GetExport(export.DisplayCode);
        Assert.Equal("Workshop", detail.FacilityName); Assert.Equal("Address A", detail.FacilityAddress);
        using var retry = await f.Staff.PostAsJsonAsync(Exports, request, Json);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(export.DisplayCode, (await retry.Content.ReadFromJsonAsync<ExportSlipDto>(Json))!.DisplayCode);
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode, new EditExportSlipRequest
        { RequestId = Guid.NewGuid(), Version = export.Version, FacilityCode = "NCC_WORKSHOP_C", ItemNos = [2] }, Json), HttpStatusCode.Conflict);
        await f.InDb(async db => { Assert.Single(await db.ExportSlips.ToListAsync()); Assert.Single(await db.Set<ExportDeviceGuard>().ToListAsync()); Assert.Empty(await db.ExportHistories.Where(x => x.ActionCode == "EDIT").ToListAsync()); });
    }

    [PostgreSqlTheory]
    [InlineData("address")]
    [InlineData("contact")]
    [InlineData("supplier")]
    public async Task Export_edit_records_complete_before_after_details_and_preserves_historical_snapshots(string change)
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(); await f.Approve(order.DisplayCode); var export = await f.SeedPendingExport(order.DisplayCode, [2]);
        await f.InDb(async db =>
        {
            var supplier = await db.Suppliers.SingleAsync(x => x.DisplayCode == "NCC_WORKSHOP_A");
            if (change == "address") supplier.Address = "Updated address";
            if (change == "contact") { supplier.Phone = "+84987654321"; supplier.Email = "new-contact@example.test"; }
            await db.SaveChangesAsync();
        });
        var request = new EditExportSlipRequest { RequestId = Guid.NewGuid(), Version = export.Version,
            FacilityCode = change == "supplier" ? "NCC_WORKSHOP_B" : "NCC_WORKSHOP_A", ItemNos = [2] };
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode, request, Json), HttpStatusCode.NoContent);
        var current = await f.GetExport(export.DisplayCode);
        Assert.Equal(export.Version + 1, current.Version);
        var history = (await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceHistoryDto>>(Exports + "/" + export.DisplayCode + "/history", Json))!;
        var entry = Assert.Single(history.Items, x => x.ActionCode == "EDIT");
        Assert.Equal("SUCCESS", entry.Outcome); Assert.Equal("TK_STAFF", entry.ActorAccountCode);
        using var before = JsonDocument.Parse(entry.BeforeData!); using var after = JsonDocument.Parse(entry.AfterData!);
        Assert.Equal(export.FacilityCode, before.RootElement.GetProperty("facilityCode").GetString());
        Assert.Equal(export.FacilityName, before.RootElement.GetProperty("facility").GetString());
        Assert.Equal(export.FacilityAddress, before.RootElement.GetProperty("facilityAddress").GetString());
        Assert.Equal(export.FacilityContact, before.RootElement.GetProperty("facilityContact").GetString());
        Assert.Equal(current.FacilityCode, after.RootElement.GetProperty("facilityCode").GetString());
        Assert.Equal(current.FacilityName, after.RootElement.GetProperty("facility").GetString());
        Assert.Equal(current.FacilityAddress, after.RootElement.GetProperty("facilityAddress").GetString());
        Assert.Equal(current.FacilityContact, after.RootElement.GetProperty("facilityContact").GetString());
        await f.InDb(async db => Assert.Equal((await db.ExportSlips.SingleAsync()).FacilityId,
            after.RootElement.GetProperty("facilityId").GetGuid()));
        var originalBefore = entry.BeforeData; var originalAfter = entry.AfterData;
        await Expect(await f.Manager.PutAsJsonAsync(Exports + "/" + export.DisplayCode, new EditExportSlipRequest
        { RequestId = Guid.NewGuid(), Version = current.Version, FacilityCode = current.FacilityCode!, ItemNos = [2], Notes = "Later edit" }, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode, request, Json), HttpStatusCode.NoContent);
        await f.InDb(async db =>
        {
            var saved = await db.ExportHistories.SingleAsync(x => x.RequestId == request.RequestId && x.ActionCode == "EDIT");
            Assert.Equal(JsonDocument.Parse(originalBefore!).RootElement.GetRawText(), JsonDocument.Parse(saved.BeforeData!).RootElement.GetRawText());
            Assert.Equal(JsonDocument.Parse(originalAfter!).RootElement.GetRawText(), JsonDocument.Parse(saved.AfterData!).RootElement.GetRawText());
            Assert.Equal(2, await db.ExportHistories.CountAsync(x => x.ActionCode == "EDIT"));
        });
        Assert.Equal("Later edit", (await f.GetExport(export.DisplayCode)).Notes);
    }

    [PostgreSqlFact]
    public async Task Supplier_link_migration_preserves_existing_unlinked_export_documents()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(); await f.Approve(order.DisplayCode); var export = await f.SeedPendingExport(order.DisplayCode, [2]);
        await f.InDb(async db =>
        {
            var migrator = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db);
            await migrator.MigrateAsync("20261104025216_ServiceExportReturnV9");
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE export_slips SET facility_id=NULL WHERE display_code={export.DisplayCode}");
            await migrator.MigrateAsync(); db.ChangeTracker.Clear();
            Assert.False(db.Database.HasPendingModelChanges());
            var existing = await db.ExportSlips.SingleAsync();
            Assert.Null(existing.FacilityId); Assert.Equal("Workshop", existing.FacilityNameSnapshot);
            Assert.Equal(3, await db.Suppliers.CountAsync()); Assert.Equal(3, await db.Devices.CountAsync());
            Assert.Single(await db.Set<ExportDeviceGuard>().ToListAsync());
        });
        var migrated = await f.GetExport(export.DisplayCode);
        Assert.Null(migrated.FacilityCode);
        Assert.Null(migrated.ApprovedAt);
        Assert.Equal(ServiceWorkflowStatus.InProgress, migrated.Status);
        Assert.Equal(export.Version + 1, migrated.Version);
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode, new EditExportSlipRequest
        { RequestId = Guid.NewGuid(), Version = migrated.Version, FacilityCode = "NCC_WORKSHOP_A", ItemNos = [2] }, Json), HttpStatusCode.NoContent);
        Assert.Equal("NCC_WORKSHOP_A", (await f.GetExport(export.DisplayCode)).FacilityCode);
    }

    [PostgreSqlFact]
    public async Task Competing_exports_and_post_recording_changes_cannot_claim_the_same_device()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode);
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(o.DisplayCode, [2]), Json)));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created); Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict); foreach (var r in responses) r.Dispose();
        var e = (await f.GetOrder(o.DisplayCode)).ExportSlips.Single(); var edit = new EditExportSlipRequest { RequestId = Guid.NewGuid(), Version = e.Version, FacilityCode = "NCC_WORKSHOP_B", ItemNos = [2, 3] };
        var both = await Task.WhenAll(f.Staff.PutAsJsonAsync(Exports + "/" + e.DisplayCode, edit, Json), f.Staff.PostAsJsonAsync(Exports + "/" + e.DisplayCode + "/cancel", new CancelServiceOrderRequest { RequestId = Guid.NewGuid(), Version = e.Version, Reason = "Cancel" }, Json));
        Assert.All(both, r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode)); foreach (var r in both) r.Dispose();
    }

    [PostgreSqlFact]
    public async Task Unrecorded_cancel_releases_only_owned_guards_and_keeps_audit_and_source_hold()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode); var a = await f.SeedPendingExport(o.DisplayCode, [2]); var b = await f.SeedPendingExport(o.DisplayCode, [3]);
        var cancel = new CancelServiceOrderRequest { RequestId = Guid.NewGuid(), Version = a.Version, Reason = "Facility closed" };
        await Expect(await f.Staff.PostAsJsonAsync(Exports + "/" + a.DisplayCode + "/cancel", cancel, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(Exports + "/" + a.DisplayCode + "/cancel", cancel, Json), HttpStatusCode.NoContent);
        Assert.Equal(ServiceWorkflowStatus.Canceled, (await f.GetExport(a.DisplayCode)).Status);
        await f.InDb(async db => { Assert.Equal(2, await db.ExportSlips.CountAsync()); Assert.Single(await db.Set<ExportDeviceGuard>().ToListAsync()); Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync()); });
        await f.ExportResults(b.DisplayCode, new() { RequestId = Guid.NewGuid(),
            Items = [new() { ItemNo = 3, Result = ExportResult.Success, RecipientName = "Workshop" }] });
        await Expect(await f.Staff.PostAsJsonAsync(Exports + "/" + b.DisplayCode + "/cancel", new CancelServiceOrderRequest { RequestId = Guid.NewGuid(), Reason = "Late" }, Json), HttpStatusCode.Conflict);
    }

    [PostgreSqlFact]
    public async Task Mixed_export_results_do_not_finalize_source_and_failed_item_can_retry()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode); var e = await f.SeedPendingExport(o.DisplayCode);
        var request = new RecordExportResultRequest { RequestId = Guid.NewGuid(), Items = [new() { ItemNo = 2, Result = ExportResult.Success, RecipientName = "Receiver" }, new() { ItemNo = 3, Result = ExportResult.Failed, FailureReason = "Unavailable" }] };
        await f.ExportResults(e.DisplayCode, request); await f.ExportResults(e.DisplayCode, request);
        var finished = await f.GetExport(e.DisplayCode); Assert.Equal(ServiceWorkflowStatus.Completed, finished.Status); Assert.Equal(ExportResult.Failed, finished.Items.Single(i => i.ItemNo == 3).Result);
        Assert.All((await f.GetOrder(o.DisplayCode)).Items, i => Assert.Equal(ServiceItemStatus.InProgress, i.ExecutionStatus));
        var createdAt = Uri.EscapeDataString(o.CreatedAt.ToOffset(TimeSpan.FromHours(7)).ToString("O"));
        var serviceFilters = Root + $"?orderType=Maintenance&createdByAccountCode=tk_staff&createdFrom={createdAt}&createdTo={createdAt}&itemStatus=InProgress&deviceCode=TB_SERVICE_1";
        var onSite = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceOrderDto>>(serviceFilters + "&executionMethod=OnSite", Json);
        var external = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceOrderDto>>(serviceFilters + "&executionMethod=External", Json);
        Assert.Equal(o.DisplayCode, Assert.Single(onSite!.Items).DisplayCode);
        Assert.Empty(external!.Items);
        var exportFilters = Exports + $"?search={e.DisplayCode}&serviceOrderCode={o.DisplayCode}&orderType=Maintenance&facility=ncc_workshop_a&itemResult=Failed&pageSize=1";
        var failed = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ExportSlipDto>>(exportFilters + "&deviceCode=TB_SERVICE_3", Json);
        var mismatched = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ExportSlipDto>>(exportFilters + "&deviceCode=TB_SERVICE_2", Json);
        Assert.Equal(e.DisplayCode, Assert.Single(failed!.Items).DisplayCode);
        Assert.Empty(mismatched!.Items);
        await f.InDb(async db => { Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync()); Assert.Equal(ExportGuardState.AwaitingReturn, (await db.Set<ExportDeviceGuard>().SingleAsync()).GuardState); });
        await f.SeedPendingExport(o.DisplayCode, [3]);
        await Expect(await f.Staff.PostAsJsonAsync(Exports + "/" + e.DisplayCode + "/result", new RecordExportResultRequest { RequestId = request.RequestId, Items = [request.Items[0]] }, Json), HttpStatusCode.Conflict, "IDEMPOTENCY_CONFLICT");
    }

    [PostgreSqlTheory]
    [InlineData(ServiceOrderType.Maintenance)]
    [InlineData(ServiceOrderType.Repair)]
    public async Task Service_results_are_available_individually_after_return(ServiceOrderType type)
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(f.Request(type));
        await f.Approve(order.DisplayCode);
        var export = await f.CreateExport(order.DisplayCode);
        var route = Root + "/" + order.DisplayCode + "/results";

        foreach (var outcome in new[] { ServiceItemStatus.Completed, ServiceItemStatus.Failed, ServiceItemStatus.NotExecuted })
            await Expect(await f.Staff.PostAsJsonAsync(route, new RecordServiceResultsRequest
            {
                RequestId = Guid.NewGuid(), Items = [new() { ItemNo = 2, Result = outcome, Description = "Attempted before return" }]
            }, Json), HttpStatusCode.Conflict, "EXPORT_RETURN_PENDING");
        await f.InDb(async db =>
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Database.ExecuteSqlRawAsync("UPDATE service_order_items SET execution_status = 'Completed' WHERE item_no = 2"));
            Assert.Equal("ck_service_result_export_custody", error.ConstraintName);
        });

        await f.CreateReturn(f.ReturnRequest(export.DisplayCode, [3],
            type == ServiceOrderType.Repair ? DeviceCondition.Good : DeviceCondition.Damaged));
        await f.Results(order.DisplayCode, [new() { ItemNo = 3, Result = ServiceItemStatus.Completed, Description = "Returned and ready" }]);
        await Expect(await f.Staff.PostAsJsonAsync(route, new RecordServiceResultsRequest
        {
            RequestId = Guid.NewGuid(), Items = [new() { ItemNo = 2, Result = ServiceItemStatus.Completed, Description = "Still out" }]
        }, Json), HttpStatusCode.Conflict, "EXPORT_RETURN_PENDING");
        Assert.Equal(ServiceWorkflowStatus.InProgress, (await f.GetOrder(order.DisplayCode)).Status);

        var returnRequest = f.ReturnRequest(export.DisplayCode, [2]);
        var itemVersion = (await f.GetOrder(order.DisplayCode)).Items.Single(x => x.ItemNo == 2).Version;
        returnRequest.Items[0] = new ReturnItemRequest
        {
            ItemNo = 2, ConditionAtReturn = DeviceCondition.Good,
            ServiceResult = new ExternalServiceResultRequest { Result = ServiceItemStatus.Completed, Description = "Returned", Version = itemVersion + 1 }
        };
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", returnRequest, Json),
            HttpStatusCode.Conflict, "VERSION_CONFLICT");
        Assert.False((await f.GetExport(export.DisplayCode)).Items.Single(x => x.ItemNo == 2).Returned);

        returnRequest.Items[0] = new ReturnItemRequest
        {
            ItemNo = 2, ConditionAtReturn = DeviceCondition.Good,
            ServiceResult = new ExternalServiceResultRequest { Result = ServiceItemStatus.Completed, Description = "Returned", Version = itemVersion }
        };
        var returned = await f.CreateReturn(returnRequest);
        Assert.Equal(returned.DisplayCode, (await f.CreateReturn(returnRequest)).DisplayCode);
        Assert.Equal(ServiceItemStatus.Completed, (await f.GetOrder(order.DisplayCode)).Items.Single(x => x.ItemNo == 2).ExecutionStatus);
        await f.Results(order.DisplayCode, [new() { ItemNo = 1, Result = ServiceItemStatus.Completed, Description = "Completed on site" }]);
        Assert.Equal(ServiceWorkflowStatus.Completed, (await f.GetOrder(order.DisplayCode)).Status);
        await f.InDb(async db =>
        {
            Assert.Empty(await db.Set<ExportDeviceGuard>().ToListAsync());
            Assert.Empty(await db.Set<ServiceOrderDeviceHold>().ToListAsync());
        });
    }

    [PostgreSqlFact]
    public async Task Repair_return_cannot_precede_the_successful_export_of_any_selected_item()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(f.Request(ServiceOrderType.Repair));
        await f.Approve(order.DisplayCode);
        var export = await f.SeedPendingExport(order.DisplayCode, [2, 3]);
        await f.ExportResults(export.DisplayCode, new() { RequestId = Guid.NewGuid(),
            Items = [new() { ItemNo = 2, Result = ExportResult.Success, RecipientName = "A" }] });
        var early = f.ReturnRequest(export.DisplayCode, [2, 3]);
        f.Host.Clock.Advance(TimeSpan.FromSeconds(10));
        await f.ExportResults(export.DisplayCode, new() { RequestId = Guid.NewGuid(),
            Items = [new() { ItemNo = 3, Result = ExportResult.Success, RecipientName = "B" }] });

        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", early, Json),
            HttpStatusCode.BadRequest, "RETURN_BEFORE_EXPORT");
        Assert.All((await f.GetExport(export.DisplayCode)).Items, line => Assert.False(line.Returned));
        await f.CreateReturn(f.ReturnRequest(export.DisplayCode, [2, 3]));
    }

    [PostgreSqlFact]
    public async Task Repair_completion_requires_a_good_return_for_the_latest_successful_export()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(f.Request(ServiceOrderType.Repair));
        await f.Approve(order.DisplayCode);
        var first = await f.CreateExport(order.DisplayCode, [2]);
        await f.CreateReturn(f.ReturnRequest(first.DisplayCode, [2], DeviceCondition.Good));
        var second = await f.CreateExport(order.DisplayCode, [2]);
        await f.CreateReturn(f.ReturnRequest(second.DisplayCode, [2], DeviceCondition.Damaged));
        var result = new RecordServiceResultsRequest { RequestId = Guid.NewGuid(),
            Items = [new() { ItemNo = 2, Result = ServiceItemStatus.Completed, Description = "Fixed" }] };
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/results", result, Json),
            HttpStatusCode.Conflict, "REPAIR_RETURN_DAMAGED");
        Assert.Equal(ServiceItemStatus.InProgress, (await f.GetOrder(order.DisplayCode)).Items.Single(i => i.ItemNo == 2).ExecutionStatus);

        var third = await f.CreateExport(order.DisplayCode, [2]);
        await f.CreateReturn(f.ReturnRequest(third.DisplayCode, [2], DeviceCondition.Good));
        await f.Results(order.DisplayCode, result.Items);
    }

    [PostgreSqlFact]
    public async Task Partial_returns_are_exactly_once_and_distinguish_actor_receiver_and_times()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode); var e = await f.CreateExport(o.DisplayCode);
        const string legacyReceiverCode = "tk_manager";
        await f.InDb(async db =>
        {
            var receiver = await db.Accounts.SingleAsync(a => a.AccountCode == "TK_MANAGER");
            receiver.AccountCode = legacyReceiverCode;
            await db.SaveChangesAsync();
        });
        var request = f.ReturnRequest(e.DisplayCode, [2]);
        f.Host.Clock.Advance(TimeSpan.FromMinutes(5));
        var first = await f.CreateReturn(request); var retry = await f.CreateReturn(request); Assert.Equal(first.DisplayCode, retry.DisplayCode);
        Assert.Equal(legacyReceiverCode, first.ReceivedByAccountCode); Assert.Equal("TK_STAFF", first.CreatedByAccountCode); Assert.True(first.ReceivedAt < first.CreatedAt);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", f.ReturnRequest(e.DisplayCode, [2]), Json), HttpStatusCode.Conflict);
        var second = await f.CreateReturn(f.ReturnRequest(e.DisplayCode, [3])); Assert.Equal(2, second.SequenceNo);
        Assert.All((await f.GetExport(e.DisplayCode)).Items, i =>
        {
            Assert.True(i.Returned); Assert.NotNull(i.ReturnSlipCode); Assert.NotNull(i.ReceivedAt);
            Assert.Equal(legacyReceiverCode, i.ReceivedByAccountCode); Assert.Equal(DeviceCondition.Damaged, i.ConditionAtReturn); Assert.Null(i.GuardState);
        });
        await f.InDb(async db => { Assert.Equal(2, await db.Set<ExportReturnSlip>().CountAsync()); Assert.Empty(await db.Set<ExportDeviceGuard>().ToListAsync()); Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync()); Assert.All(await db.ServiceOrderItems.ToListAsync(), i => Assert.Equal(ServiceItemStatus.InProgress, i.ExecutionStatus)); });
        var history = await f.Staff.GetFromJsonAsync<JsonElement>("/api/v1/export-return-slips/" + first.DisplayCode + "/history"); Assert.Equal(2, history.GetProperty("totalCount").GetInt32());
        using var page = await f.Staff.GetAsync("/api/v1/export-return-slips?exportSlipCode=" + e.DisplayCode); Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Competing_returns_have_one_winner_and_no_duplicate_release()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode); var e = await f.CreateExport(o.DisplayCode, [2]);
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", f.ReturnRequest(e.DisplayCode, [2]), Json)));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created); Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict); foreach (var r in responses) r.Dispose();
        await f.InDb(async db => { Assert.Single(await db.Set<ExportReturnSlip>().ToListAsync()); Assert.Single(await db.Set<ExportReturnSlipItem>().ToListAsync()); Assert.Equal(2, await db.Set<ExportReturnHistory>().CountAsync()); });
    }

    [PostgreSqlFact]
    public async Task Return_rejects_future_time_bad_condition_mixed_source_and_changed_retry()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode); var a = await f.CreateExport(o.DisplayCode, [2]); var b = await f.CreateExport(o.DisplayCode, [3]);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", f.ReturnRequest(a.DisplayCode, [2, 3]), Json), HttpStatusCode.BadRequest);
        var request = f.ReturnRequest(a.DisplayCode, [2]);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", new CreateExportReturnRequest { RequestId = Guid.NewGuid(), ExportSlipCode = a.DisplayCode, HandoverPersonName = "A", ReceivedByAccountCode = "TK_MANAGER", ReceivedAt = f.Host.Clock.GetUtcNow().AddSeconds(1), Items = request.Items }, Json), HttpStatusCode.BadRequest);
        await f.CreateReturn(request);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", new CreateExportReturnRequest { RequestId = request.RequestId, ExportSlipCode = a.DisplayCode, HandoverPersonName = "Different", ReceivedByAccountCode = request.ReceivedByAccountCode, ReceivedAt = request.ReceivedAt, Items = request.Items }, Json), HttpStatusCode.Conflict, "IDEMPOTENCY_CONFLICT");
    }

    [PostgreSqlFact]
    public async Task Database_guards_enforce_completion_release_and_immutable_returns()
    {
        await using var f = await Fixture.CreateAsync(); var o = await f.CreateOrder(); await f.Approve(o.DisplayCode); var e = await f.SeedPendingExport(o.DisplayCode, [2]);
        await f.InDb(async db =>
        {
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM service_order_device_holds"));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM export_device_guards"));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("UPDATE export_slips SET status='Completed', completed_at=now()"));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM service_order_history"));
            Assert.False(db.Database.HasPendingModelChanges());
        });
        await f.ExportResults(e.DisplayCode, new() { RequestId = Guid.NewGuid(), Items = [new() { ItemNo = 2, Result = ExportResult.Success, RecipientName = "A" }] }); await f.CreateReturn(f.ReturnRequest(e.DisplayCode, [2]));
        await f.InDb(async db =>
        {
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("UPDATE export_return_slips SET notes='changed'"));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM export_return_slip_items"));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("UPDATE export_slip_items SET result='Failed'"));
        });
    }

    [PostgreSqlFact]
    public async Task Migration_can_down_up_when_empty_and_fails_closed_on_legacy_data()
    {
        await using var f = await Fixture.CreateAsync();
        await f.InDb(async db =>
        {
            var migrator = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db); await migrator.MigrateAsync("20261103223600_DamageReportsGroup14");
            await migrator.MigrateAsync(); Assert.False(db.Database.HasPendingModelChanges()); Assert.Equal(3, await db.Devices.CountAsync());
            await migrator.MigrateAsync("20261103223600_DamageReportsGroup14");
            var id = Guid.NewGuid(); var request = Guid.NewGuid(); var creator = await db.Accounts.SingleAsync(a => a.AccountCode == "TK_STAFF");
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO service_orders(id,order_type,display_code,create_request_id,create_request_hash,status,created_by_account_id,created_at,version) VALUES ({id},'Maintenance','BT_LEGACY',{request},{new string('A', 64)},'PendingApproval',{creator.Id},{f.Host.Clock.GetUtcNow()},0)");
            var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
            Assert.Contains("empty legacy", error.MessageText); Assert.Equal(1, await db.ServiceOrders.CountAsync());
            Assert.Equal(3, await db.Devices.CountAsync());
        });
    }

    [PostgreSqlTheory]
    [InlineData("CREATE")]
    [InlineData("EXPORT_COMPLETED")]
    [InlineData("EDIT")]
    [InlineData("CANCEL")]
    [InlineData("ITEM_RESULT_RECORDED")]
    [InlineData("RETURN_SLIP_RECORDED")]
    public async Task Export_and_return_audit_failure_rolls_back_document_items_and_guards(string action)
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(); await f.Approve(order.DisplayCode);
        if (action is "CREATE" or "EXPORT_COMPLETED")
        {
            f.Host.Failures.FailNextExportAction = action;
            await Expect(await f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(order.DisplayCode), Json), HttpStatusCode.ServiceUnavailable);
            await f.InDb(async db =>
            {
                Assert.Empty(await db.ExportSlips.ToListAsync());
                Assert.Empty(await db.ExportHistories.ToListAsync());
                Assert.Empty(await db.Set<ExportDeviceGuard>().ToListAsync());
                Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync());
            });
            return;
        }
        var export = await f.SeedPendingExport(order.DisplayCode);
        HttpResponseMessage response;
        if (action == "EDIT")
        {
            f.Host.Failures.FailNextExportAction = action;
            response = await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode,
                new EditExportSlipRequest { RequestId = Guid.NewGuid(), Version = export.Version, FacilityCode = "NCC_WORKSHOP_B", ItemNos = [2] }, Json);
        }
        else if (action == "CANCEL")
        {
            f.Host.Failures.FailNextExportAction = action;
            response = await f.Staff.PostAsJsonAsync(Exports + "/" + export.DisplayCode + "/cancel",
                new CancelServiceOrderRequest { RequestId = Guid.NewGuid(), Reason = "Not needed" }, Json);
        }
        else
        {
            var result = new RecordExportResultRequest { RequestId = Guid.NewGuid(), Items = [new() { ItemNo = 2, Result = ExportResult.Success, RecipientName = "A" }, new() { ItemNo = 3, Result = ExportResult.Failed, FailureReason = "Closed" }] };
            if (action == "ITEM_RESULT_RECORDED")
            {
                f.Host.Failures.FailNextExportAction = action;
                response = await f.Staff.PostAsJsonAsync(Exports + "/" + export.DisplayCode + "/result", result, Json);
            }
            else
            {
                await f.ExportResults(export.DisplayCode, result);
                f.Host.Failures.FailNextReturnAction = action;
                response = await f.Staff.PostAsJsonAsync("/api/v1/export-return-slips", f.ReturnRequest(export.DisplayCode, [2]), Json);
            }
        }
        await Expect(response, HttpStatusCode.ServiceUnavailable);
        var current = await f.GetExport(export.DisplayCode);
        Assert.Equal("Workshop", current.FacilityName); Assert.Equal(2, current.Items.Count);
        await f.InDb(async db =>
        {
            Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync());
            Assert.Empty(await db.Set<ExportReturnSlip>().ToListAsync());
            Assert.Empty(await db.Set<ExportReturnHistory>().ToListAsync());
            Assert.Equal(action == "RETURN_SLIP_RECORDED" ? 1 : 2, await db.Set<ExportDeviceGuard>().CountAsync());
            if (action != "RETURN_SLIP_RECORDED") Assert.All(current.Items, i => Assert.Null(i.Result));
        });
    }

    [PostgreSqlFact]
    public async Task Successful_return_allows_a_new_export_while_source_item_remains_in_progress()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(); await f.Approve(order.DisplayCode);
        var first = await f.CreateExport(order.DisplayCode, [2]);
        await f.CreateReturn(f.ReturnRequest(first.DisplayCode, [2]));
        var next = await f.CreateExport(order.DisplayCode, [2]);
        Assert.Equal(2, next.SequenceNo); Assert.NotEqual(first.DisplayCode, next.DisplayCode);
        Assert.True(Assert.Single((await f.GetExport(first.DisplayCode)).Items).Returned);
        Assert.Equal(ExportResult.Success, Assert.Single(next.Items).Result);
        await f.InDb(async db => { Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync()); Assert.Single(await db.Set<ExportDeviceGuard>().ToListAsync()); });
    }

    [PostgreSqlFact]
    public async Task Maintenance_results_without_versions_only_finalize_a_running_item_once()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder();
        var url = Root + "/" + order.DisplayCode + "/results";
        var request = new RecordServiceResultsRequest
        {
            RequestId = Guid.NewGuid(),
            Items = [new() { ItemNo = 1, Result = ServiceItemStatus.Completed, Description = "Maintenance done" }]
        };

        await Expect(await f.Staff.PostAsJsonAsync(url, request, Json), HttpStatusCode.Conflict, "INVALID_WORKFLOW_TRANSITION");
        await f.Approve(order.DisplayCode);
        await Expect(await f.Staff.PostAsJsonAsync(url, request, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(url, request, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(url, new RecordServiceResultsRequest
        {
            RequestId = Guid.NewGuid(),
            Items = [new() { ItemNo = 1, Result = ServiceItemStatus.Failed, Description = "Different result" }]
        }, Json), HttpStatusCode.Conflict, "INVALID_WORKFLOW_TRANSITION");
        Assert.Equal(ServiceItemStatus.Completed, (await f.GetOrder(order.DisplayCode)).Items.Single(item => item.ItemNo == 1).ExecutionStatus);
    }

    [PostgreSqlFact]
    public async Task Maintenance_result_response_reflects_saved_item_completion_and_releases_device_holds()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder();
        await f.Approve(order.DisplayCode);
        var url = Root + "/" + order.DisplayCode + "/results?includeOrder=true";

        var partial = await SaveAsync(new ServiceItemResultRequest { ItemNo = 1, Result = ServiceItemStatus.Completed, Description = "Maintenance done" });
        Assert.Equal(ServiceWorkflowStatus.InProgress, partial.Status);
        var item = partial.Items.Single(item => item.ItemNo == 1);
        Assert.Equal(ServiceItemStatus.Completed, item.ExecutionStatus);
        Assert.NotNull(item.ResultRecordedAt);
        var device = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Devices.DTOs.DeviceDto>("/api/v1/devices/" + item.DeviceCode, Json);
        Assert.Equal(CSVC.UseCases.Devices.DTOs.DeviceAvailability.Available, device!.Availability);

        var complete = await SaveAsync(
            new() { ItemNo = 2, Result = ServiceItemStatus.NotExecuted, Description = "No external work" },
            new() { ItemNo = 3, Result = ServiceItemStatus.NotExecuted, Description = "No external work" });
        Assert.Equal(ServiceWorkflowStatus.Completed, complete.Status);
        Assert.NotNull(complete.CompletedAt);
        var detail = await f.GetOrder(order.DisplayCode);
        var orders = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceOrderDto>>(
            Root + "?orderType=Maintenance&status=Completed&search=" + order.DisplayCode, Json);
        var listed = Assert.Single(orders!.Items);
        foreach (var read in new[] { detail, listed })
        {
            Assert.Equal(order.DisplayCode, read.DisplayCode);
            Assert.Equal(ServiceWorkflowStatus.Completed, read.Status);
            Assert.Equal(complete.Version, read.Version);
            Assert.Equal(complete.Items.Select(i => i.ExecutionStatus), read.Items.Select(i => i.ExecutionStatus));
        }
        await f.InDb(async db => Assert.Empty(await db.Set<ServiceOrderDeviceHold>().ToListAsync()));

        async Task<ServiceOrderDto> SaveAsync(params ServiceItemResultRequest[] items)
        {
            using var response = await f.Staff.PostAsJsonAsync(url,
                new RecordServiceResultsRequest { RequestId = Guid.NewGuid(), Items = [.. items] }, Json);
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<ServiceOrderDto>(Json))!;
        }
    }

    [PostgreSqlFact]
    public async Task Professional_results_accept_current_item_versions_after_another_item_changes_the_order()
    {
        await using var f = await Fixture.CreateAsync();
        var created = await f.CreateOrder();
        await f.Approve(created.DisplayCode);
        var approved = await f.GetOrder(created.DisplayCode);
        var url = Root + "/" + approved.DisplayCode + "/results";

        Task<HttpResponseMessage> RecordAsync(int itemNo, int? itemVersion) => f.Staff.PostAsJsonAsync(url,
            new RecordServiceResultsRequest
            {
                RequestId = Guid.NewGuid(),
                Version = approved.Version,
                Items = [new() { ItemNo = itemNo, Version = itemVersion, Result = ServiceItemStatus.NotExecuted, Description = "No work" }]
            }, Json);

        await Expect(await RecordAsync(2, approved.Items.Single(item => item.ItemNo == 2).Version), HttpStatusCode.NoContent);
        await Expect(await RecordAsync(1, null), HttpStatusCode.Conflict, "VERSION_CONFLICT");
        await Expect(await RecordAsync(2, approved.Items.Single(item => item.ItemNo == 2).Version), HttpStatusCode.Conflict, "VERSION_CONFLICT");
        await Expect(await RecordAsync(1, approved.Items.Single(item => item.ItemNo == 1).Version), HttpStatusCode.NoContent);

        var updated = await f.GetOrder(approved.DisplayCode);
        Assert.Equal(approved.Version + 2, updated.Version);
        Assert.Equal(ServiceItemStatus.NotExecuted, updated.Items.Single(item => item.ItemNo == 1).ExecutionStatus);
        Assert.Equal(ServiceItemStatus.InProgress, updated.Items.Single(item => item.ItemNo == 3).ExecutionStatus);
    }

    [PostgreSqlFact]
    public async Task Professional_result_after_return_releases_hold_and_failed_audit_rolls_back_release()
    {
        await using var f = await Fixture.CreateAsync();
        var order = await f.CreateOrder(); await f.Approve(order.DisplayCode);
        var export = await f.CreateExport(order.DisplayCode, [2]);
        await f.CreateReturn(f.ReturnRequest(export.DisplayCode, [2]));
        var result = new RecordServiceResultsRequest { RequestId = Guid.NewGuid(), Version = (await f.GetOrder(order.DisplayCode)).Version, Items = [new() { ItemNo = 2, Result = ServiceItemStatus.Failed, Description = "Cannot repair" }] };
        f.Host.Failures.FailNextServiceAction = "HOLD_RELEASED";
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/results", result, Json), HttpStatusCode.ServiceUnavailable);
        await f.InDb(async db => { Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync()); Assert.Empty(await db.ServiceOrderHistories.Where(h => h.ActionCode == "HOLD_RELEASED").ToListAsync()); });
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/results", result, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/results", result, Json), HttpStatusCode.NoContent);
        await f.InDb(async db => Assert.Equal(2, await db.Set<ServiceOrderDeviceHold>().CountAsync()));
    }

    [PostgreSqlFact]
    public async Task Reconciliation_without_eligible_holds_is_a_durable_no_change()
    {
        await using var f = await Fixture.CreateAsync(); var order = await f.CreateOrder(); await f.Approve(order.DisplayCode);
        var request = new ServiceTransitionRequest { RequestId = Guid.NewGuid() };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await f.Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/reconcile-holds", request, Json);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(0, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("released").GetInt32());
        }
        await f.InDb(async db => { Assert.Equal(3, await db.Set<ServiceOrderDeviceHold>().CountAsync()); Assert.Single(await db.ServiceOrderHistories.Where(h => h.ActionCode == "HOLDS_RECONCILED").ToListAsync()); });
    }

    [PostgreSqlFact]
    public async Task Noop_edit_keeps_version_and_persists_retry_hash()
    {
        await using var f = await Fixture.CreateAsync(); var order = await f.CreateOrder(); await f.Approve(order.DisplayCode);
        var export = await f.SeedPendingExport(order.DisplayCode);
        var request = new EditExportSlipRequest { RequestId = Guid.NewGuid(), Version = export.Version, FacilityCode = export.FacilityCode!, ItemNos = [2, 3] };
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode, request, Json), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode, request, Json), HttpStatusCode.NoContent);
        Assert.Equal(export.Version, (await f.GetExport(export.DisplayCode)).Version);
        await f.InDb(async db => Assert.Equal(AuditOutcome.NoChange, (await db.ExportHistories.SingleAsync(h => h.ActionCode == "EDIT")).Outcome));
        await Expect(await f.Staff.PutAsJsonAsync(Exports + "/" + export.DisplayCode,
            new EditExportSlipRequest { RequestId = request.RequestId, Version = request.Version, FacilityCode = "NCC_WORKSHOP_B", ItemNos = [2, 3] }, Json), HttpStatusCode.Conflict, "IDEMPOTENCY_CONFLICT");
    }

    [PostgreSqlFact]
    public async Task Permission_uses_active_session_role_and_current_equipment_department()
    {
        await using var f = await Fixture.CreateAsync();
        var source = await f.CreateOrder(); await f.Approve(source.DisplayCode);
        var export = await f.CreateExport(source.DisplayCode, [2]);
        await f.InDb(async db =>
        {
            var other = new CSVC.Core.Departments.Department { Code = "PB_MOVED", Name = "Moved" }; db.Add(other);
            var account = await db.Accounts.SingleAsync(a => a.AccountCode == "TK_STAFF");
            (await db.UserProfiles.SingleAsync(p => p.Id == account.UserProfileId)).DepartmentId = other.Id;
            await db.SaveChangesAsync();
        });
        await Expect(await f.Staff.GetAsync(Root), HttpStatusCode.Forbidden, "EQUIPMENT_ACCOUNT_DEPARTMENT_MISMATCH");
        await Expect(await f.Staff.PostAsJsonAsync(Root, f.Request(), Json), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PostAsJsonAsync(Exports, f.ExportRequest(source.DisplayCode, [3]), Json),
            HttpStatusCode.Forbidden, "EQUIPMENT_ACCOUNT_DEPARTMENT_MISMATCH");
        await Expect(await f.Staff.PostAsJsonAsync(Exports + "/" + export.DisplayCode + "/result",
            new RecordExportResultRequest { RequestId = Guid.NewGuid(),
                Items = [new() { ItemNo = 2, Result = ExportResult.Success, RecipientName = "Courier" }] }, Json),
            HttpStatusCode.Forbidden, "EQUIPMENT_ACCOUNT_DEPARTMENT_MISMATCH");
    }

    [PostgreSqlFact]
    public async Task Repair_optional_report_link_requires_same_device_and_does_not_change_report()
    {
        await using var f = await Fixture.CreateAsync();
        using var created = await f.Staff.PostAsJsonAsync("/api/v1/damage-reports", new
        {
            requestId = Guid.NewGuid(), deviceCode = "TB_SERVICE_1", incidentType = "DAMAGE",
            incidentDescription = "Fails intermittently", detectedAt = f.Host.Clock.GetUtcNow().AddMinutes(-5)
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var report = await created.Content.ReadFromJsonAsync<JsonElement>(); var code = report.GetProperty("reportCode").GetString();
        async Task<string> Source(string external, string device)
        {
            using var received = await f.Manager.PostAsJsonAsync("/api/v1/procurement-requests/simulated-events", new { eventId = Guid.NewGuid(), externalCode = external, sourceVersion = 1, action = "Create", request = new { requestType = "Repair", title = "Inherited repair", requestingDepartmentCode = "PB_TEST", sourceStatus = "Submitted", createdAt = f.Host.Clock.GetUtcNow().AddHours(-1), updatedAt = f.Host.Clock.GetUtcNow().AddMinutes(-10), lines = new[] { new { sourceLineCode = "L1", kind = "Equipment", description = "Repair device", quantity = 1, unit = "Cai", deviceCode = device, damageReportCode = code } } } });
            Assert.Equal(HttpStatusCode.OK, received.StatusCode); var sourceCode = (await received.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("displayCode").GetString()!;
            using var assigned = await f.Manager.PostAsJsonAsync("/api/v1/procurement-requests/" + sourceCode + "/assignment", new { requestId = Guid.NewGuid(), version = (await f.Manager.GetFromJsonAsync<JsonElement>("/api/v1/procurement-requests/" + sourceCode)).GetProperty("summary").GetProperty("version").GetInt32(), assigneeAccountCode = "TK_STAFF" });
            Assert.True(assigned.StatusCode == HttpStatusCode.NoContent, await assigned.Content.ReadAsStringAsync()); return sourceCode;
        }
        var sourceCode = await Source("REPORT-GOOD", "TB_SERVICE_1");
        using var started = await f.Staff.PostAsJsonAsync("/api/v1/procurement-requests/" + sourceCode + "/start-repair", new { requestId = Guid.NewGuid(), version = (await f.Manager.GetFromJsonAsync<JsonElement>("/api/v1/procurement-requests/" + sourceCode)).GetProperty("summary").GetProperty("version").GetInt32(), items = new[] { new { sourceLineCode = "L1", executionMethod = "OnSite" } } });
        Assert.True(started.StatusCode == HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        var source = (await started.Content.ReadFromJsonAsync<ServiceOrderDto>(Json))!;
        Assert.Equal(code, source.Items.Single().DamageReportCode); Assert.Equal(code, (await f.GetOrder(source.DisplayCode)).Items.Single().DamageReportCode);
        var linked = await f.Staff.GetFromJsonAsync<CSVC.UseCases.Common.PagedResult<ServiceOrderDto>>(
            Root + $"?orderType=Repair&damageReportCode={Uri.EscapeDataString(code!)}", Json);
        Assert.Equal(source.DisplayCode, Assert.Single(linked!.Items).DisplayCode);
        var invalid = await Source("REPORT-BAD", "TB_SERVICE_2");
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/procurement-requests/" + invalid + "/start-repair", new { requestId = Guid.NewGuid(), version = (await f.Manager.GetFromJsonAsync<JsonElement>("/api/v1/procurement-requests/" + invalid)).GetProperty("summary").GetProperty("version").GetInt32(), items = new[] { new { sourceLineCode = "L1", executionMethod = "OnSite" } } }), HttpStatusCode.BadRequest);
        await f.InDb(async db => { var original = await db.DamageReports.SingleAsync(); Assert.Equal(1, original.RowVersion); Assert.Null(original.LastUpdatedAt); Assert.Single(await db.RepairItemDetails.ToListAsync()); });
    }

    [PostgreSqlFact]
    public async Task Composite_foreign_keys_reject_wrong_source_hold_and_mixed_return_parent()
    {
        await using var f = await Fixture.CreateAsync();
        var first = await f.CreateOrder(); var other = await f.CreateOrder();
        await f.InDb(async db =>
        {
            var source = await db.ServiceOrders.SingleAsync(o => o.DisplayCode == first.DisplayCode);
            var foreign = await db.ServiceOrders.SingleAsync(o => o.DisplayCode == other.DisplayCode);
            var item = await db.ServiceOrderItems.SingleAsync(i => i.ServiceOrderId == foreign.Id && i.ItemNo == 2);
            var actor = await db.Accounts.SingleAsync(a => a.AccountCode == "TK_MANAGER");
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO service_order_device_holds(device_id,service_order_id,service_order_item_id,held_by_account_id,held_at,version) VALUES ({item.DeviceId},{source.Id},{item.Id},{actor.Id},{f.Host.Clock.GetUtcNow()},1)"));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        });
        await f.Approve(first.DisplayCode);
        var a = await f.CreateExport(first.DisplayCode, [2]); var b = await f.CreateExport(first.DisplayCode, [3]);
        await f.CreateReturn(f.ReturnRequest(a.DisplayCode, [2]));
        await f.InDb(async db =>
        {
            var header = await db.Set<ExportReturnSlip>().SingleAsync();
            var export = await db.ExportSlips.SingleAsync(e => e.DisplayCode == b.DisplayCode);
            var line = await db.ExportSlipItems.SingleAsync(l => l.ExportSlipId == export.Id);
            var id = Guid.NewGuid();
            var headerError = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO export_return_slip_items(id,return_slip_id,export_slip_id,export_slip_item_id,device_code_snapshot,device_name_snapshot,condition_at_return) VALUES ({id},{header.Id},{export.Id},{line.Id},'TEST','TEST','GOOD')"));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, headerError.SqlState);
            var itemError = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO export_return_slip_items(id,return_slip_id,export_slip_id,export_slip_item_id,device_code_snapshot,device_name_snapshot,condition_at_return) VALUES ({id},{header.Id},{header.ExportSlipId},{line.Id},'TEST','TEST','GOOD')"));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, itemError.SqlState);
        });
    }

    private static async Task Expect(HttpResponseMessage response, HttpStatusCode status, string? code = null)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == status, $"Expected {(int)status}, received {(int)response.StatusCode}: {body}");
            if (code is not null) Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
        }
    }

    private sealed class Fixture(AccountTestDatabase database, AccountApiTestHost host, HttpClient staff, HttpClient manager, Guid department) : IAsyncDisposable
    {
        public AccountApiTestHost Host { get; } = host;
        public HttpClient Staff { get; } = staff;
        public HttpClient Manager { get; } = manager;
        public Guid Department { get; } = department;
        public static async Task<Fixture> CreateAsync()
        {
            var db = await AccountTestDatabase.CreateAsync();
            var host = new AccountApiTestHost(db.ConnectionString);
            try
            {
                var seed = await host.SeedAsync();
                var staff = host.CreateClient(); var manager = host.CreateClient();
                staff.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.StaffToken);
                manager.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ManagerToken);
                var f = new Fixture(db, host, staff, manager, seed.Department);
                await f.InDb(async context =>
                {
                    var settings = await context.EquipmentSettings.SingleAsync(); settings.EquipmentDepartmentId = seed.Department;
                    foreach (var label in new[] { "A", "B", "C" })
                        context.Add(new CSVC.Core.Suppliers.Supplier { DisplayCode = "NCC_WORKSHOP_" + label,
                            Name = label == "A" ? "Workshop" : "Workshop " + label,
                            Address = "Address " + label, Phone = "+8490000000" + label.Length,
                            Email = "workshop" + label.ToLowerInvariant() + "@example.test" });
                    var category = new DeviceCategory { DisplayCode = "CAT_SERVICE", Name = "Service test" };
                    context.Add(category);
                    foreach (var n in Enumerable.Range(1, 3))
                    {
                        context.Add(new DeviceIdentity { DeviceCode = "TB_SERVICE_" + n, Barcode = "BC_SERVICE_" + n, ReservedAt = host.Clock.GetUtcNow() });
                        context.Add(new Device
                        {
                            DeviceCode = "TB_SERVICE_" + n,
                            Barcode = "BC_SERVICE_" + n,
                            Name = "Device " + n,
                            Quantity = 1,
                            CategoryId = category.Id,
                            DepartmentId = seed.Department,
                            ResponsibleAccountId = seed.Staff
                        });
                    }
                    await context.SaveChangesAsync();
                });
                return f;
            }
            catch { await host.DisposeAsync(); await db.DisposeAsync(); throw; }
        }
        public CreateServiceOrderRequest Request(ServiceOrderType type = ServiceOrderType.Maintenance) => new()
        {
            RequestId = Guid.NewGuid(),
            OrderType = type,
            Items = Enumerable.Range(1, 3).Select(n => new ServiceItemRequest
            {
                DeviceCode = "TB_SERVICE_" + n,
                ExecutionMethod = n == 1 ? ExecutionMethod.OnSite : ExecutionMethod.External,
                WorkDescription = "Check device"
            }).ToList()
        };
        public CreateExportSlipRequest ExportRequest(string code, List<int>? items = null) => new() { RequestId = Guid.NewGuid(), ServiceOrderCode = code, FacilityCode = "NCC_WORKSHOP_A", ItemNos = items ?? [2, 3] };
        public CreateExportReturnRequest ReturnRequest(string code, List<int> items, DeviceCondition condition = DeviceCondition.Damaged) => new()
        {
            RequestId = Guid.NewGuid(), ExportSlipCode = code, HandoverPersonName = "Courier", ReceivedByAccountCode = "TK_MANAGER",
            ReceivedAt = Host.Clock.GetUtcNow(), Items = items.Select(n => new ReturnItemRequest { ItemNo = n, ConditionAtReturn = condition }).ToList()
        };
        public async Task<ExportReturnDto> CreateReturn(CreateExportReturnRequest request) { using var response = await Staff.PostAsJsonAsync("/api/v1/export-return-slips", request, Json); var text = await response.Content.ReadAsStringAsync(); Assert.True(response.StatusCode == HttpStatusCode.Created, text); return JsonSerializer.Deserialize<ExportReturnDto>(text, Json)!; }
        public async Task<ExportSlipDto> CreateExport(string code, List<int>? items = null) { using var response = await Staff.PostAsJsonAsync(Exports, ExportRequest(code, items), Json); var text = await response.Content.ReadAsStringAsync(); Assert.True(response.StatusCode == HttpStatusCode.Created, text); return JsonSerializer.Deserialize<ExportSlipDto>(text, Json)!; }
        public async Task<ExportSlipDto> SeedPendingExport(string orderCode, List<int>? itemNumbers = null)
        {
            var code = "PX-LEGACY-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
            await InDb(async db =>
            {
                var order = await db.ServiceOrders.Include(o => o.Items).SingleAsync(o => o.DisplayCode == orderCode);
                var supplier = await db.Suppliers.SingleAsync(x => x.DisplayCode == "NCC_WORKSHOP_A");
                var actor = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_STAFF");
                var now = Host.Clock.GetUtcNow();
                var sequence = await db.ExportSlips.CountAsync(x => x.ServiceOrderId == order.Id) + 1;
                var slip = new ExportSlip
                {
                    DisplayCode = code, ServiceOrderId = order.Id, SequenceNo = sequence, Status = ServiceWorkflowStatus.InProgress,
                    CreateRequestId = Guid.NewGuid(), CreateRequestHash = new string('A', 64),
                    FacilityId = supplier.Id, FacilityNameSnapshot = supplier.Name, FacilityAddressSnapshot = supplier.Address,
                    FacilityContactSnapshot = $"{supplier.Phone} | {supplier.Email}", CreatedByAccountId = actor.Id, CreatedAt = now
                };
                db.ExportSlips.Add(slip);
                foreach (var item in order.Items.Where(i => (itemNumbers ?? [2, 3]).Contains(i.ItemNo)))
                {
                    var line = new ExportSlipItem { ExportSlipId = slip.Id, ServiceOrderItemId = item.Id,
                        DeviceCodeSnapshot = item.DeviceCodeSnapshot, DeviceNameSnapshot = item.DeviceNameSnapshot };
                    slip.Items.Add(line);
                    db.Set<ExportDeviceGuard>().Add(new()
                    {
                        DeviceId = item.DeviceId, ExportSlipItemId = line.Id, GuardState = ExportGuardState.HeldForExport,
                        AcquiredAt = now, ChangedAt = now
                    });
                }
                await db.SaveChangesAsync();
            });
            return await GetExport(code);
        }
        public async Task<ExportSlipDto> GetExport(string code) => (await Staff.GetFromJsonAsync<ExportSlipDto>(Exports + "/" + code, Json))!;
        public async Task ExportResults(string code, RecordExportResultRequest request) => await Expect(await Staff.PostAsJsonAsync(Exports + "/" + code + "/result", request, Json), HttpStatusCode.NoContent);
        public async Task<ServiceOrderDto> CreateOrder(CreateServiceOrderRequest? request = null, bool publish = true)
        {
            using var response = await Staff.PostAsJsonAsync(Root, request ?? Request(), Json);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Created, body);
            var order = JsonSerializer.Deserialize<ServiceOrderDto>(body, Json)!;
            if (!publish || order.Status != ServiceWorkflowStatus.Created) return order;
            await Expect(await Staff.PostAsJsonAsync(Root + "/" + order.DisplayCode + "/submit-draft",
                new ServiceTransitionRequest { RequestId = Guid.NewGuid(), Version = order.Version }, Json), HttpStatusCode.NoContent);
            return await GetOrder(order.DisplayCode);
        }
        public async Task Approve(string code, ServiceTransitionRequest? request = null)
            => await Expect(await Manager.PostAsJsonAsync(Root + "/" + code + "/approve", request ?? new() { RequestId = Guid.NewGuid() }, Json), HttpStatusCode.NoContent);
        public async Task Results(string code, List<ServiceItemResultRequest> items)
            => await Expect(await Staff.PostAsJsonAsync(Root + "/" + code + "/results", new RecordServiceResultsRequest { RequestId = Guid.NewGuid(), Items = items }, Json), HttpStatusCode.NoContent);
        public async Task<ServiceOrderDto> GetOrder(string code) => (await Staff.GetFromJsonAsync<ServiceOrderDto>(Root + "/" + code, Json))!;
        public async Task InDb(Func<CsvcDbContext, Task> action)
        {
            await using var scope = Host.Services.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<CsvcDbContext>());
        }
        public async ValueTask DisposeAsync()
        {
            Staff.Dispose(); Manager.Dispose(); await Host.DisposeAsync(); await database.DisposeAsync();
        }
    }
}

public sealed class PostgreSqlTheoryAttribute : TheoryAttribute
{
    public PostgreSqlTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CSVC_POSTGRES_TEST_CONNECTION")))
            Skip = "Set CSVC_POSTGRES_TEST_CONNECTION to an isolated PostgreSQL test server.";
    }
}

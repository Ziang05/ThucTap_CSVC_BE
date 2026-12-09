using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using CSVC.Core.Devices;
using CSVC.Core.ProcurementRequests;
using CSVC.UseCases.ProcurementRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CSVC.API.Tests;

public sealed class ProcurementPlanningTests
{
    private const string Root = "/api/v1/procurement-requests";
    private static Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
        => SourceRequestAssignmentTests.Read(response, status);
    private static async Task Expect(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.NoContent)
    { using (response) Assert.True(response.StatusCode == status, await response.Content.ReadAsStringAsync()); }
    private static Task<int> Version(EquipmentStaffWorkflowTests.Fixture f, string code) => SourceRequestAssignmentTests.Version(f, code);
    private static async Task<string> Create(EquipmentStaffWorkflowTests.Fixture f, string external, int quantity = 1, bool material = false, int lines = 1, string department = "PB_TARGET")
    {
        var response = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new {
            eventId = Guid.NewGuid(), externalCode = external, sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = "Request " + external, requestingDepartmentCode = department, sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z",
                lines = Enumerable.Range(1, lines).Select(i => new { sourceLineCode = "L" + i, kind = material ? "Material" : "Equipment",
                    description = material ? "Paper" : "Printer " + i, quantity, unit = "CAI", categoryCode = material ? null : "CAT_ROLE", materialCode = material ? "MAT-PLAN" : null }) }
        }));
        return response.GetProperty("displayCode").GetString()!;
    }
    private static async Task<string> Split(EquipmentStaffWorkflowTests.Fixture f, string parent, string title, params string[] lines)
    {
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parent + "/split", new { requestId = Guid.NewGuid(), version = await Version(f, parent),
            tasks = new[] { new { title, sourceLineCodes = lines, assigneeAccountCode = "TK_STAFF" } } }));
        var detail = await Read(await f.Manager.GetAsync(Root + "/" + parent));
        return detail.GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("title").GetString() == title).GetProperty("displayCode").GetString()!;
    }
    private static async Task<object> Plan(EquipmentStaffWorkflowTests.Fixture f, string code, decimal quantity, params string[] deviceCodes)
        => new { requestId = Guid.NewGuid(), version = await Version(f, code), lines = new[] { new { sourceLineCode = "L1", quantity, deviceCodes } } };
    private static object Allocation(string code, params string[] devices) => new { sourceRequestCode = code,
        sourceDepartmentCode = "PB_TEST", targetDepartmentCode = "PB_TARGET", targetResponsibleAccountCode = "TK_DEPARTMENT", reason = "Task stock allocation",
        items = devices.Select(deviceCode => new { sourceLineCode = "L1", deviceCode }) };

    [PostgreSqlFact]
    public async Task Stock_reserved_for_QTTB_can_only_be_put_into_use_through_its_own_request()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var task = await Split(f, await Create(f, "INTERNAL-PLAN", department: "PB_TEST"), "Internal stock", "L1");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", await Plan(f, task, 1, "TB-ROLE-001")));
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/devices/TB-ROLE-001/put-into-use", new { responsibleAccountCode = "TK_STAFF" }), HttpStatusCode.Conflict);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", Allocation(task, "TB-ROLE-001")), HttpStatusCode.BadRequest);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/devices/put-into-use", new { sourceRequestCode = task,
            items = new[] { new { sourceLineCode = "L1", deviceCode = "TB-ROLE-001", responsibleAccountCode = "TK_STAFF" } } }));
        Assert.Equal("Completed", (await Read(await f.Manager.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
        await f.InDb(async db => {
            Assert.Empty(await db.DeviceOperationHolds.ToArrayAsync());
            Assert.Equal(1, (await db.Set<ProcurementStockReservation>().SingleAsync()).ConsumedQuantity);
        });
    }

    [PostgreSqlFact]
    public async Task Legacy_split_commands_keep_their_original_hash_and_replay_after_contract_extension()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var parent = await Create(f, "LEGACY-REPLAY");
        var command = new { requestId = Guid.NewGuid(), version = await Version(f, parent),
            tasks = new[] { new { title = "Legacy task", sourceLineCodes = new[] { "L1" } } } };
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parent + "/split", command));
        var oldHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ProcurementJson.Write(new { code = parent, input = command }))));
        await f.InDb(async db => Assert.Equal(oldHash, (await db.Set<ProcurementRequestEvent>().SingleAsync(e => e.CommandId == command.requestId)).PayloadHash));
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parent + "/split", command));
        Assert.Single((await Read(await f.Manager.GetAsync(Root + "/" + parent))).GetProperty("tasks").EnumerateArray());
    }

    [PostgreSqlFact]
    public async Task A_later_line_keeps_its_selected_devices_instead_of_lending_them_to_an_earlier_line_of_the_same_catalog()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var task = await Split(f, await Create(f, "LINE-OWNERSHIP", quantity: 2, lines: 2), "Same catalog", "L1", "L2");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", new {
            requestId = Guid.NewGuid(), version = await Version(f, task), lines = new[] {
                new { sourceLineCode = "L1", quantity = 0, deviceCodes = Array.Empty<string>() },
                new { sourceLineCode = "L2", quantity = 2, deviceCodes = new[] { "TB-ROLE-001", "TB-ROLE-002" } }
            }
        }));
        var rows = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("lines");
        Assert.Equal(0, rows[0].GetProperty("availableQuantity").GetDecimal());
        Assert.Equal(2, rows[1].GetProperty("availableQuantity").GetDecimal());
        Assert.Equal(0, (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock-devices?sourceLineCode=L1"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(2, (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock-devices?sourceLineCode=L2"))).GetProperty("totalCount").GetInt32());
    }

    [PostgreSqlFact]
    public async Task Incremental_split_assigns_whole_lines_atomically_and_filters_before_line_paging()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var parent = await Create(f, "INCREMENTAL", lines: 3);
        var first = await Split(f, parent, "Printers north", "L1", "L2");
        var detail = await Read(await f.Manager.GetAsync(Root + "/" + parent));
        Assert.True(detail.GetProperty("canSplit").GetBoolean());
        Assert.Equal("TK_STAFF", (await Read(await f.Staff.GetAsync(Root + "/" + first))).GetProperty("assignment").GetProperty("accountCode").GetString());
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parent + "/split", new { requestId = Guid.NewGuid(), version = await Version(f, parent),
            tasks = new[] { new { title = "Duplicate", sourceLineCodes = new[] { "L1" }, assigneeAccountCode = "TK_STAFF" } } }), HttpStatusCode.Conflict);
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parent + "/split", new { requestId = Guid.NewGuid(), version = await Version(f, parent),
            tasks = new[] { new { title = "Invalid owner", sourceLineCodes = new[] { "L3" }, assigneeAccountCode = "TK_DEPARTMENT" } } }), HttpStatusCode.BadRequest);
        await f.InDb(async db => {
            (await db.Set<ProcurementRequest>().SingleAsync(t => t.DisplayCode == first)).Status = ProcurementRequestStatus.Completed;
            await db.SaveChangesAsync();
        });
        Assert.Equal("InProgress", (await Read(await f.Manager.GetAsync(Root + "/" + parent))).GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal(0, (await Read(await f.Manager.GetAsync(Root + "?status=Completed"))).GetProperty("totalCount").GetInt32());
        var second = await Split(f, parent, "Printers south", "L3");
        detail = await Read(await f.Manager.GetAsync(Root + "/" + parent));
        Assert.False(detail.GetProperty("canSplit").GetBoolean());
        Assert.Equal(2, detail.GetProperty("tasks").GetArrayLength());
        Assert.All(detail.GetProperty("lines").EnumerateArray(), l => Assert.False(string.IsNullOrWhiteSpace(l.GetProperty("taskCode").GetString())));
        var page = await Read(await f.Manager.GetAsync(Root + "/task-lines?lineKind=Equipment&itemSearch=Printer&taskSearch=north&requestSearch=INCREMENTAL&pageSize=1&page=2"));
        Assert.Equal(2, page.GetProperty("totalCount").GetInt32());
        Assert.Equal("L2", Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("line").GetProperty("sourceLineCode").GetString());
        Assert.Equal(0, (await Read(await f.Manager.GetAsync(Root + "/task-lines?lineKind=Material"))).GetProperty("totalCount").GetInt32());
        await f.InDb(async db => {
            var tasks = await db.Set<ProcurementRequest>().Where(t => t.DisplayCode == first || t.DisplayCode == second).Select(t => t.Id).ToArrayAsync();
            var taskLines = await db.Set<ProcurementRequestLine>().Where(l => tasks.Contains(l.RequestId)).ToArrayAsync();
            Assert.Equal(3, taskLines.Select(l => l.SourceRequestLineId).Distinct().Count());
            Assert.All(taskLines, l => Assert.NotNull(l.SourceRequestLineId));
        });
        var cancelledParent = await Create(f, "PARTIAL-CANCEL", lines: 2);
        await Split(f, cancelledParent, "Only first line", "L1");
        await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new { eventId = Guid.NewGuid(), externalCode = "PARTIAL-CANCEL", sourceVersion = 2, action = "Cancel", reason = "Cancel the whole request" }));
        Assert.Equal("Cancelled", (await Read(await f.Manager.GetAsync(Root + "/" + cancelledParent))).GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal(1, (await Read(await f.Manager.GetAsync(Root + "?status=Cancelled"))).GetProperty("totalCount").GetInt32());
    }

    [PostgreSqlFact]
    public async Task Upgrade_backfills_line_ownership_without_inventing_stock_selections()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var parent = await Create(f, "UPGRADE", lines: 2);
        var task = await Split(f, parent, "Legacy task", "L1", "L2");
        await f.InDb(async db => {
            db.ChangeTracker.Clear();
            var migrator = db.Database.GetService<IMigrator>();
            await migrator.MigrateAsync("20261202084253_ProcurementRequestTasks");
            await migrator.MigrateAsync();
            db.ChangeTracker.Clear();
            var record = await db.Set<ProcurementRequest>().Include(r => r.Lines).SingleAsync(r => r.DisplayCode == task);
            Assert.Null(record.StockPlanConfirmedAt);
            Assert.All(record.Lines, l => { Assert.NotNull(l.SourceRequestLineId); Assert.Equal(0, l.StockFulfillmentQuantity); });
            Assert.Empty(await db.Set<ProcurementStockReservation>().ToArrayAsync());
        });
    }

    [PostgreSqlFact]
    public async Task Selecting_stock_is_versioned_replayable_exclusive_and_blocks_other_workflows()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var parent = await Create(f, "EXCLUSIVE");
        var task = await Split(f, parent, "Printer", "L1");
        var command = await Plan(f, task, 1, "TB-ROLE-001");
        await Expect(await f.Manager.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", command), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", command));
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", command));
        var stock = await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"));
        Assert.True(stock.GetProperty("hasFulfillmentPlan").GetBoolean());
        Assert.True(stock.GetProperty("canAllocate").GetBoolean());
        Assert.Equal(1, stock.GetProperty("lines")[0].GetProperty("stockFulfillmentQuantity").GetDecimal());
        Assert.Equal(0, stock.GetProperty("lines")[0].GetProperty("remainingPurchaseQuantity").GetDecimal());
        var choices = await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock-devices?sourceLineCode=L1&search=001"));
        Assert.True(Assert.Single(choices.GetProperty("items").EnumerateArray()).GetProperty("selected").GetBoolean());
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", f.TransferBody()), HttpStatusCode.Conflict);
        var loanBody = JsonSerializer.SerializeToElement(f.LoanBody("TB-ROLE-001"));
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/device-loans", new { lenderDepartmentCode = "PB_TEST", purpose = "Borrow reserved equipment",
            dueAt = loanBody.GetProperty("dueAt").GetDateTimeOffset(), items = new[] { new { deviceCode = "TB-ROLE-001" } } }), HttpStatusCode.Conflict);
        await Expect(await f.Staff.PutAsJsonAsync("/api/v1/devices/TB-ROLE-001", new { name = "Changed while reserved" }), HttpStatusCode.Conflict);
        var another = await Split(f, await Create(f, "SECOND"), "Other printer", "L1");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + another + "/stock-fulfillment", await Plan(f, another, 1, "TB-ROLE-001")), HttpStatusCode.Conflict);
        await f.InDb(async db => {
            Assert.Single(await db.Set<ProcurementStockReservation>().ToArrayAsync());
            Assert.Single(await db.Set<ProcurementRequestEvent>().Where(e => e.Action == "STOCK_FULFILLMENT_SAVED").ToArrayAsync());
        });
        var legacy = await Create(f, "LEGACY-PLANNED");
        await SourceRequestAssignmentTests.Assign(f, legacy);
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + legacy + "/stock-fulfillment", await Plan(f, legacy, 1, "TB-ROLE-002")));
        Assert.False((await Read(await f.Manager.GetAsync(Root + "/" + legacy))).GetProperty("canSplit").GetBoolean());
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + legacy + "/split", new { requestId = Guid.NewGuid(), version = await Version(f, legacy),
            tasks = new[] { new { title = "Would strand the parent's reservation", sourceLineCodes = new[] { "L1" }, assigneeAccountCode = "TK_STAFF" } } }), HttpStatusCode.Conflict);
    }

    [PostgreSqlFact]
    public async Task Allocation_transfers_reservations_and_cancellation_restores_them_until_source_cancellation()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var parent = await Create(f, "RESTORE");
        var task = await Split(f, parent, "Reserved printer", "L1");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", await Plan(f, task, 1, "TB-ROLE-001")));
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", Allocation(task, "TB-ROLE-002")), HttpStatusCode.BadRequest);
        var transfer = await Read(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", Allocation(task, "TB-ROLE-001")), HttpStatusCode.Created);
        await f.InDb(async db => Assert.Equal(DeviceOperationKind.Transfer, (await db.DeviceOperationHolds.SingleAsync()).OperationKind));
        await Expect(await f.Staff.PostAsync("/api/v1/device-transfers/" + transfer.GetProperty("transferCode").GetString() + "/cancel", null));
        await f.InDb(async db => Assert.Equal(DeviceOperationKind.Procurement, (await db.DeviceOperationHolds.SingleAsync()).OperationKind));
        await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new { eventId = Guid.NewGuid(), externalCode = "RESTORE", sourceVersion = 2, action = "Cancel", reason = "No longer needed" }));
        await f.InDb(async db => {
            Assert.Empty(await db.DeviceOperationHolds.ToArrayAsync());
            Assert.Empty(await db.Set<ProcurementStockReservation>().ToArrayAsync());
        });
    }

    [PostgreSqlFact]
    public async Task Concurrent_tasks_cannot_reserve_the_same_device()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var first = await Split(f, await Create(f, "RACE-A"), "First", "L1");
        var second = await Split(f, await Create(f, "RACE-B"), "Second", "L1");
        var firstPlan = await Plan(f, first, 1, "TB-ROLE-001");
        var secondPlan = await Plan(f, second, 1, "TB-ROLE-001");
        var responses = await Task.WhenAll(f.Staff.PutAsJsonAsync(Root + "/" + first + "/stock-fulfillment", firstPlan),
            f.Staff.PutAsJsonAsync(Root + "/" + second + "/stock-fulfillment", secondPlan));
        try {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.NoContent);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        } finally { foreach (var response in responses) response.Dispose(); }
        await f.InDb(async db => {
            Assert.Single(await db.DeviceOperationHolds.ToArrayAsync());
            Assert.Single(await db.Set<ProcurementStockReservation>().ToArrayAsync());
        });
    }

    [PostgreSqlFact]
    public async Task Chosen_stock_drives_purchase_target_and_completed_receipts_reduce_remaining_without_double_counting()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var task = await Split(f, await Create(f, "BUY-REMAINDER", quantity: 2), "Buy one", "L1");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", await Plan(f, task, 1, "TB-ROLE-001")));
        await PurchaseTrackingTests.Track(f, task); // Physical stock is sufficient, but the user chooses to buy one.
        await Read(await f.Manager.PostAsJsonAsync("/api/v1/suppliers", new { displayCode = "PLAN-SUPPLIER", name = "Supplier" }), HttpStatusCode.Created);
        async Task<HttpResponseMessage> Receipt(string device) => await f.Staff.PostAsJsonAsync("/api/v1/device-receipts", new {
            sourceRequestCode = task, supplierCode = "PLAN-SUPPLIER", requestingDepartmentCode = "PB_TARGET", deliveryDate = "2026-10-21", deliveryBatch = "1",
            items = new[] { new { sourceLineCode = "L1", deviceCode = device, categoryCode = "CAT_ROLE", name = "New printer", serialNumber = "SERIAL-PLAN" } }
        });
        var receipt = await Read(await Receipt("TB-PLAN-NEW"), HttpStatusCode.Created);
        Assert.Equal(0, (await Read(await f.Staff.GetAsync(Root + "/" + task + "/received-devices"))).GetArrayLength());
        var receiptCode = receipt.GetProperty("receiptCode").GetString()!;
        await Expect(await f.Manager.PostAsync("/api/v1/device-receipts/" + receiptCode + "/approve", null));
        await Expect(await f.Staff.PostAsync("/api/v1/device-receipts/" + receiptCode + "/complete", null));
        var row = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("lines")[0];
        Assert.Equal(1, row.GetProperty("purchaseTargetQuantity").GetDecimal());
        Assert.Equal(1, row.GetProperty("receivedQuantity").GetDecimal());
        Assert.Equal(0, row.GetProperty("remainingPurchaseQuantity").GetDecimal());
        var received = Assert.Single((await Read(await f.Staff.GetAsync(Root + "/" + task + "/received-devices"))).EnumerateArray());
        Assert.Equal("TB-PLAN-NEW", received.GetProperty("deviceCode").GetString());
        Assert.Equal(receiptCode, received.GetProperty("receiptCode").GetString());
        Assert.Contains(receiptCode, received.GetProperty("receiptPath").GetString());
        await Expect(await Receipt("TB-PLAN-EXCESS"), HttpStatusCode.BadRequest);
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", await Plan(f, task, 1, "TB-PLAN-NEW")), HttpStatusCode.BadRequest);
        await Read(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", Allocation(task, "TB-ROLE-001", "TB-PLAN-NEW")), HttpStatusCode.Created);
        await Expect(await f.Department.PostAsJsonAsync(Root + "/" + task + "/receive", new { requestId = Guid.NewGuid(), version = await Version(f, task), receivedInFull = true,
            items = new[] { new { deviceCode = "TB-ROLE-001", condition = "Good" }, new { deviceCode = "TB-PLAN-NEW", condition = "Good" } } }));
        row = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("lines")[0];
        Assert.Equal(1, row.GetProperty("receivedQuantity").GetDecimal());
        await f.InDb(async db => {
            Assert.Empty(await db.DeviceOperationHolds.ToArrayAsync());
            Assert.Equal(1, (await db.Set<ProcurementStockReservation>().SingleAsync()).ConsumedQuantity);
        });
    }

    [PostgreSqlFact]
    public async Task Material_commitments_protect_stock_from_other_tasks_and_unrelated_issues_and_are_released_on_cancel()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        const string materials = "/api/v1/materials";
        await Read(await f.Staff.PostAsJsonAsync(materials + "/units", new { code = "CAI", name = "Piece", decimalPlaces = 0 }));
        await Read(await f.Staff.PostAsJsonAsync(materials, new { code = "MAT-PLAN", name = "Paper", unitCode = "CAI", kind = "Material" }));
        var receipt = await Read(await f.Staff.PostAsJsonAsync(materials + "/documents", new { requestId = Guid.NewGuid(), kind = "Receipt", reason = "Initial stock",
            lines = new[] { new { materialCode = "MAT-PLAN", quantity = 3, condition = "New" } } }));
        await Expect(await f.Staff.PostAsJsonAsync(materials + "/documents/" + receipt.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = receipt.GetProperty("summary").GetProperty("version").GetInt32() }));
        var parent = await Create(f, "MATERIAL-PLAN", quantity: 2, material: true);
        var first = await Split(f, parent, "First materials", "L1");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + first + "/stock-fulfillment", await Plan(f, first, 2)));
        var second = await Split(f, await Create(f, "MATERIAL-OTHER", quantity: 2, material: true), "Other materials", "L1");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + second + "/stock-fulfillment", await Plan(f, second, 2)), HttpStatusCode.Conflict);
        var issue = await Read(await f.Staff.PostAsJsonAsync(materials + "/documents", new { requestId = Guid.NewGuid(), kind = "Issue", reason = "Unrelated issue", targetDepartmentCode = "PB_TARGET",
            lines = new[] { new { materialCode = "MAT-PLAN", quantity = 2, condition = "New" } } }));
        await Expect(await f.Staff.PostAsJsonAsync(materials + "/documents/" + issue.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = issue.GetProperty("summary").GetProperty("version").GetInt32() }), HttpStatusCode.Conflict);
        await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new { eventId = Guid.NewGuid(), externalCode = "MATERIAL-PLAN", sourceVersion = 2, action = "Cancel", reason = "Release stock" }));
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + second + "/stock-fulfillment", await Plan(f, second, 2)));
        var later = await Split(f, await Create(f, "MATERIAL-LINES", quantity: 2, material: true, lines: 2), "Same material lines", "L1", "L2");
        await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + later + "/stock-fulfillment", new {
            requestId = Guid.NewGuid(), version = await Version(f, later), lines = new[] {
                new { sourceLineCode = "L1", quantity = 0, deviceCodes = Array.Empty<string>() },
                new { sourceLineCode = "L2", quantity = 1, deviceCodes = Array.Empty<string>() }
            }
        }));
        var rows = (await Read(await f.Staff.GetAsync(Root + "/" + later + "/stock"))).GetProperty("materialLines");
        Assert.Equal(0, rows[0].GetProperty("availableQuantity").GetDecimal());
        Assert.Equal(1, rows[1].GetProperty("availableQuantity").GetDecimal());
    }
}

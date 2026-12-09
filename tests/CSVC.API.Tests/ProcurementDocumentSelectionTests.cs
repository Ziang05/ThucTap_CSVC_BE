using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.ProcurementRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.API.Tests;

public sealed partial class ProcurementDocumentSelectionTests
{
    private const string Root = "/api/v1/procurement-requests";
    private static Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK) => SourceRequestAssignmentTests.Read(response, status);
    private static async Task Expect(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.NoContent)
    { using (response) Assert.True(response.StatusCode == status, await response.Content.ReadAsStringAsync()); }
    private static Task<int> Version(EquipmentStaffWorkflowTests.Fixture f, string code) => SourceRequestAssignmentTests.Version(f, code);
    private static async Task<string> Task(EquipmentStaffWorkflowTests.Fixture f, string external, int quantity = 1, bool material = false, int lineCount = 1, string department = "PB_TARGET")
    {
        await f.InDb(async db => {
            if (!await db.Suppliers.AnyAsync(s => s.DisplayCode == "NCC_ROLE"))
            { db.Add(new CSVC.Core.Suppliers.Supplier { DisplayCode = "NCC_ROLE", Name = "Supplier" }); await db.SaveChangesAsync(); }
        });
        var parent = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new {
            eventId = Guid.NewGuid(), externalCode = external, sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = external, requestingDepartmentCode = department, sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z", lines = Enumerable.Range(1, lineCount).Select(i => new {
                    sourceLineCode = "L" + i, kind = material ? "Material" : "Equipment", description = material ? "Paper" : "Printer",
                    quantity, unit = "CAI", categoryCode = material ? null : "CAT_ROLE", materialCode = material ? "MAT-PLAN" : null }) }
        }));
        var parentCode = parent.GetProperty("displayCode").GetString()!;
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parentCode + "/split", new { requestId = Guid.NewGuid(), version = await Version(f, parentCode),
            tasks = new[] { new { title = external, sourceLineCodes = Enumerable.Range(1, lineCount).Select(i => "L" + i), assigneeAccountCode = "TK_STAFF" } } }));
        return (await Read(await f.Manager.GetAsync(Root + "/" + parentCode))).GetProperty("tasks")[0].GetProperty("displayCode").GetString()!;
    }
    private static async Task Plan(EquipmentStaffWorkflowTests.Fixture f, string task, params (string Line, decimal Quantity, string[] Devices)[] rows)
        => await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", new { requestId = Guid.NewGuid(), version = await Version(f, task),
            lines = rows.Select(r => new { sourceLineCode = r.Line, quantity = r.Quantity, deviceCodes = r.Devices }) }));
    private static object Line(string task, int version, decimal quantity = 1, string source = "L1", bool incoming = false, string? deviceCode = null)
        => new { taskCode = task, sourceLineCode = source, version, quantity,
            devices = incoming ? new[] { new { name = "Incoming " + task + source, deviceCode, serialNumber = task + source } } : [] };
    private static object Command(string kind, object[] rows, Guid? requestId = null, string responsible = "TK_DEPARTMENT")
        => new { requestId = requestId ?? Guid.NewGuid(), kind, reason = "Selected source lines", supplierCode = "NCC_ROLE", deliveryDate = "2026-10-21", deliveryBatch = "1", responsibleAccountCode = responsible, lines = rows };
    private static async Task<string> Create(EquipmentStaffWorkflowTests.Fixture f, string kind, object[] rows)
        => (await Read(await f.Staff.PostAsJsonAsync(Root + "/documents", Command(kind, rows)))).GetProperty("documentCode").GetString()!;
    private static async Task FinishReceipt(EquipmentStaffWorkflowTests.Fixture f, string code)
    { await Expect(await f.Manager.PostAsync("/api/v1/device-receipts/" + code + "/approve", null)); await Expect(await f.Staff.PostAsync("/api/v1/device-receipts/" + code + "/complete", null)); }
    private static async Task MaterialCatalog(EquipmentStaffWorkflowTests.Fixture f)
    {
        await Read(await f.Staff.PostAsJsonAsync("/api/v1/materials/units", new { code = "CAI", name = "Piece", decimalPlaces = 2 }));
        await Read(await f.Staff.PostAsJsonAsync("/api/v1/materials", new { code = "MAT-PLAN", name = "Paper", unitCode = "CAI", kind = "Material" }));
    }
    private static async Task PostMaterial(EquipmentStaffWorkflowTests.Fixture f, string code)
        => await Expect(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents/" + code + "/post", new { requestId = Guid.NewGuid(), version = 1 }));

    [PostgreSqlFact]
    public async Task Shared_equipment_receipt_binds_identical_source_codes_to_their_own_tasks_and_replays_one_command()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var first = await Task(f, "BATCH-IN-A", 2); var second = await Task(f, "BATCH-IN-B", 2);
        await Plan(f, first, ("L1", 0, [])); await Plan(f, second, ("L1", 0, []));
        var rows = new[] { Line(first, await Version(f, first), incoming: true), Line(second, await Version(f, second), incoming: true) };
        var preview = await Read(await f.Staff.PostAsJsonAsync(Root + "/documents/preview", new { kind = "EquipmentReceipt", lines = rows }));
        Assert.Equal(2, preview.GetProperty("lines").GetArrayLength());
        var requestId = Guid.NewGuid();
        var command = Command("EquipmentReceipt", rows, requestId);
        var result = await Read(await f.Staff.PostAsJsonAsync(Root + "/documents", command));
        var code = result.GetProperty("documentCode").GetString()!;
        Assert.Equal(code, (await Read(await f.Staff.PostAsJsonAsync(Root + "/documents", command))).GetProperty("documentCode").GetString());
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentReceipt", rows, requestId, responsible: "DIFFERENT")), HttpStatusCode.Conflict);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentReceipt", rows)), HttpStatusCode.Conflict);
        await FinishReceipt(f, code);
        foreach (var task in new[] { first, second })
        {
            var stock = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("lines")[0];
            Assert.Equal(1, stock.GetProperty("receivedQuantity").GetDecimal()); Assert.Equal(1, stock.GetProperty("remainingPurchaseQuantity").GetDecimal());
            var incoming = Assert.Single((await Read(await f.Staff.GetAsync(Root + "/" + task + "/received-devices"))).EnumerateArray());
            Assert.Equal(code, incoming.GetProperty("receiptCode").GetString()); Assert.Contains(task, incoming.GetProperty("name").GetString());
        }
        await f.InDb(async db => { Assert.Equal(2, await db.Set<ProcurementDocumentLink>().CountAsync()); Assert.Single(await db.DeviceReceipts.ToArrayAsync()); });
    }

    [PostgreSqlFact]
    public async Task Shared_allocation_releases_holds_atomically_and_restores_both_sources_on_cancel()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var first = await Task(f, "BATCH-OUT-A"); var second = await Task(f, "BATCH-OUT-B");
        await Plan(f, first, ("L1", 1, ["TB-ROLE-001"])); await Plan(f, second, ("L1", 1, ["TB-ROLE-002"]));
        var rows = new[] { Line(first, await Version(f, first)), Line(second, await Version(f, second)) };
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentAllocation", rows, responsible: "TK_STAFF")), HttpStatusCode.BadRequest);
        await f.InDb(async db => { Assert.Equal(2, await db.DeviceOperationHolds.CountAsync(h => h.OperationKind == CSVC.Core.Devices.DeviceOperationKind.Procurement)); Assert.Empty(await db.DeviceTransfers.ToArrayAsync()); });
        var code = await Create(f, "EquipmentAllocation", rows);
        await f.InDb(async db => Assert.Equal(2, await db.DeviceOperationHolds.CountAsync(h => h.OperationKind == CSVC.Core.Devices.DeviceOperationKind.Transfer)));
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers/" + code + "/cancel", new { reason = "Wrong batch" }));
        await f.InDb(async db => Assert.Equal(2, await db.DeviceOperationHolds.CountAsync(h => h.OperationKind == CSVC.Core.Devices.DeviceOperationKind.Procurement)));
        code = await Create(f, "EquipmentAllocation", [Line(first, await Version(f, first)), Line(second, await Version(f, second))]);
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/device-transfers/" + code + "/handover-complete", new {
            items = new[] { new { deviceCode = "TB-ROLE-001", condition = "Good" }, new { deviceCode = "TB-ROLE-002", condition = "Good" } } }));
        foreach (var task in new[] { first, second }) Assert.Equal("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
        await f.InDb(async db => { Assert.Empty(await db.DeviceOperationHolds.ToArrayAsync()); Assert.All(await db.Set<ProcurementStockReservation>().ToArrayAsync(), r => Assert.Equal(1, r.ConsumedQuantity)); });
    }

    [PostgreSqlFact]
    public async Task Selected_equipment_line_can_be_delivered_before_other_lines_and_later_receipts_complete_the_task()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var task = await Task(f, "PARTIAL-LINES", lineCount: 2);
        await Plan(f, task, ("L1", 1, ["TB-ROLE-001"]), ("L2", 0, []));
        var first = await Create(f, "EquipmentAllocation", [Line(task, await Version(f, task))]);
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/device-transfers/" + first + "/handover-complete", new { items = new[] { new { deviceCode = "TB-ROLE-001", condition = "Good" } } }));
        Assert.NotEqual("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
        var receipt = await Create(f, "EquipmentReceipt", [Line(task, await Version(f, task), source: "L2", incoming: true)]);
        await FinishReceipt(f, receipt);
        var incoming = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/received-devices")))[0].GetProperty("deviceCode").GetString();
        await f.InDb(async db => {
            var category = new CSVC.Core.DeviceCategories.DeviceCategory { DisplayCode = "CAT_CHANGED", Name = "Changed catalog" };
            db.Add(category); (await db.Devices.SingleAsync(d => d.DeviceCode == incoming)).CategoryId = category.Id; await db.SaveChangesAsync();
        });
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents/preview", new { kind = "EquipmentAllocation", lines = new[] { Line(task, await Version(f, task), source: "L2") } }), HttpStatusCode.Conflict);
        await f.InDb(async db => { (await db.Devices.SingleAsync(d => d.DeviceCode == incoming)).CategoryId = (await db.DeviceCategories.SingleAsync(c => c.DisplayCode == "CAT_ROLE")).Id; await db.SaveChangesAsync(); });
        var second = await Create(f, "EquipmentAllocation", [Line(task, await Version(f, task), source: "L2")]);
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/device-transfers/" + second + "/handover-complete", new { items = new[] { new { deviceCode = incoming, condition = "Good" } } }));
        Assert.Equal("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task Shared_material_receipts_track_fractional_batches_per_source_and_issue_all_selected_lines_together()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await MaterialCatalog(f);
        var first = await Task(f, "MAT-BATCH-A", 2, material: true); var second = await Task(f, "MAT-BATCH-B", 2, material: true);
        await Plan(f, first, ("L1", 0, [])); await Plan(f, second, ("L1", 0, []));
        foreach (var quantity in new[] { 1.25m, 0.75m })
        {
            var code = await Create(f, "MaterialReceipt", [Line(first, await Version(f, first), quantity), Line(second, await Version(f, second), quantity)]);
            await PostMaterial(f, code);
            var detail = await Read(await f.Staff.GetAsync(Root + "/" + second));
            Assert.All(detail.GetProperty("documents").EnumerateArray(), doc => Assert.Single(doc.GetProperty("materialBindings").EnumerateArray()));
        }
        foreach (var task in new[] { first, second })
        {
            var stock = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("materialLines")[0];
            Assert.Equal(2, stock.GetProperty("receivedQuantity").GetDecimal()); Assert.Equal(0, stock.GetProperty("remainingPurchaseQuantity").GetDecimal());
        }
        var issue = await Create(f, "MaterialIssue", [Line(first, await Version(f, first), 2), Line(second, await Version(f, second), 2)]);
        await PostMaterial(f, issue);
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/receive", new { requestId = Guid.NewGuid(), version = 2 }));
        foreach (var task in new[] { first, second }) Assert.Equal("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task Selection_validates_roles_scope_department_and_versions_before_creating_any_document()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var first = await Task(f, "VALID-A"); var second = await Task(f, "VALID-B", department: "PB_TEST");
        await Plan(f, first, ("L1", 0, [])); await Plan(f, second, ("L1", 0, []));
        var one = Line(first, await Version(f, first), incoming: true);
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/documents/preview", new { kind = "EquipmentReceipt", lines = new[] { one } }), HttpStatusCode.Forbidden);
        await Expect(await f.Department.PostAsJsonAsync(Root + "/documents", Command("EquipmentReceipt", [one])), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentReceipt", [one, Line(second, await Version(f, second), incoming: true)])), HttpStatusCode.BadRequest);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("MaterialReceipt", [one])), HttpStatusCode.BadRequest);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentReceipt", [Line(first, await Version(f, first) - 1, incoming: true)])), HttpStatusCode.Conflict);
        await f.InDb(async db => Assert.Empty(await db.DeviceReceipts.ToArrayAsync()));
    }

    [PostgreSqlFact]
    public async Task Material_selected_line_uses_its_own_commitment_and_does_not_require_other_lines_to_be_ready()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await MaterialCatalog(f);
        var stock = await Read(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents", new { requestId = Guid.NewGuid(), kind = "Receipt", reason = "Seed",
            lines = new[] { new { materialCode = "MAT-PLAN", quantity = 2, condition = "New" } } }));
        await PostMaterial(f, stock.GetProperty("summary").GetProperty("code").GetString()!);
        var task = await Task(f, "MAT-PARTIAL", 2, material: true, lineCount: 2);
        await Plan(f, task, ("L1", 2, []), ("L2", 0, []));
        await Plan(f, task, ("L1", 0, []), ("L2", 2, []));
        var issue = await Create(f, "MaterialIssue", [Line(task, await Version(f, task), 2, "L2")]);
        await PostMaterial(f, issue);
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/receive", new { requestId = Guid.NewGuid(), version = 2 }));
        Assert.NotEqual("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
        var receipt = await Create(f, "MaterialReceipt", [Line(task, await Version(f, task), 2)]);
        await PostMaterial(f, receipt);
        issue = await Create(f, "MaterialIssue", [Line(task, await Version(f, task), 2)]);
        await PostMaterial(f, issue);
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/receive", new { requestId = Guid.NewGuid(), version = 2 }));
        Assert.Equal("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task Concurrent_receipts_cannot_duplicate_one_line_and_cancelling_a_pending_batch_restores_its_purchase_capacity()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var task = await Task(f, "INCOMING-RACE"); await Plan(f, task, ("L1", 0, []));
        var rows = new[] { Line(task, await Version(f, task), incoming: true) };
        var results = await System.Threading.Tasks.Task.WhenAll(f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentReceipt", rows)), f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentReceipt", rows)));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK); Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        var created = await Read(results.Single(r => r.StatusCode == HttpStatusCode.OK));
        var code = created.GetProperty("documentCode").GetString();
        await Expect(await f.Staff.PostAsync("/api/v1/device-receipts/" + code + "/cancel", null));
        var stock = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("lines")[0];
        Assert.Equal(0, stock.GetProperty("receivedQuantity").GetDecimal()); Assert.Equal(1, stock.GetProperty("remainingPurchaseQuantity").GetDecimal());
        await Create(f, "EquipmentReceipt", [Line(task, await Version(f, task), incoming: true)]);
        await f.InDb(async db => Assert.Equal(2, await db.DeviceReceipts.CountAsync()));
    }

    [PostgreSqlFact]
    public async Task Shared_equipment_for_QTTB_is_recorded_as_one_atomic_internal_use_batch()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var first = await Task(f, "SELF-A", department: "PB_TEST"); var second = await Task(f, "SELF-B", department: "PB_TEST");
        await Plan(f, first, ("L1", 1, ["TB-ROLE-001"])); await Plan(f, second, ("L1", 1, ["TB-ROLE-002"]));
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentAllocation", [Line(first, await Version(f, first)), Line(second, await Version(f, second))])), HttpStatusCode.BadRequest);
        await f.InDb(async db => Assert.Equal(2, await db.DeviceOperationHolds.CountAsync()));
        var created = await Read(await f.Staff.PostAsJsonAsync(Root + "/documents", Command("EquipmentAllocation", [Line(first, await Version(f, first)), Line(second, await Version(f, second))], responsible: "TK_STAFF")));
        Assert.Equal("InternalUse", created.GetProperty("kind").GetString());
        foreach (var task in new[] { first, second }) Assert.Equal("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
        await f.InDb(async db => { Assert.Empty(await db.DeviceOperationHolds.ToArrayAsync()); Assert.Equal(2, await db.Devices.CountAsync(d => d.UseState == CSVC.Core.Devices.DeviceUseState.InUse)); });
    }
}

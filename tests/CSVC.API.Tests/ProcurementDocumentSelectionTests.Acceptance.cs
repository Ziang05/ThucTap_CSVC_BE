using System.Net;
using System.Net.Http.Json;
using CSVC.Core.ProcurementRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.API.Tests;

public sealed partial class ProcurementDocumentSelectionTests
{
    private static async Task SeedMaterialStock(EquipmentStaffWorkflowTests.Fixture f, decimal quantity)
    {
        await MaterialCatalog(f);
        var doc = await Read(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents", new {
            requestId = Guid.NewGuid(), kind = "Receipt", reason = "Acceptance stock",
            lines = new[] { new { materialCode = "MAT-PLAN", quantity } }
        }));
        await PostMaterial(f, doc.GetProperty("summary").GetProperty("code").GetString()!);
    }

    [PostgreSqlFact]
    public async Task Material_plan_rejects_need_stock_and_precision_overruns_without_leaving_partial_commitments()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await SeedMaterialStock(f, 1.5m);
        var task = await Task(f, "MATERIAL-BOUNDS", 2, material: true);
        var version = await Version(f, task);
        foreach (var (quantity, status) in new[] { (2.01m, HttpStatusCode.BadRequest), (1.501m, HttpStatusCode.BadRequest), (1.51m, HttpStatusCode.Conflict) }) {
            await Expect(await f.Staff.PutAsJsonAsync(Root + "/" + task + "/stock-fulfillment", new { requestId = Guid.NewGuid(), version,
                lines = new[] { new { sourceLineCode = "L1", quantity, deviceCodes = Array.Empty<string>() } } }), status);
            await f.InDb(async db => Assert.Empty(await db.Set<ProcurementStockReservation>().ToArrayAsync()));
            Assert.Equal(version, await Version(f, task));
        }
        await Plan(f, task, ("L1", 0, []));
        var row = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("materialLines")[0];
        Assert.Equal(2, row.GetProperty("remainingPurchaseQuantity").GetDecimal());
        await Plan(f, task, ("L1", 1.25m, []));
        row = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("materialLines")[0];
        Assert.Equal(0.75m, row.GetProperty("remainingPurchaseQuantity").GetDecimal());
    }

    [PostgreSqlFact]
    public async Task Concurrent_staff_cannot_overcommit_fractional_material_stock_and_releasing_a_plan_makes_it_available_again()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await SeedMaterialStock(f, 1.5m);
        await f.InDb(async db => {
            var other = await db.Accounts.SingleAsync(a => a.AccountCode == "TK_FOREIGN");
            (await db.UserProfiles.SingleAsync(p => p.Id == other.UserProfileId)).DepartmentId = (await db.Departments.SingleAsync(d => d.Code == "PB_TEST")).Id;
            await db.SaveChangesAsync();
        });
        var first = await Task(f, "CONCURRENT-MAT-A", 2, material: true);
        var second = await Task(f, "CONCURRENT-MAT-B", 2, material: true);
        await SourceRequestAssignmentTests.Assign(f, second, "TK_FOREIGN");
        object PlanBody(int version, decimal quantity) => new { requestId = Guid.NewGuid(), version,
            lines = new[] { new { sourceLineCode = "L1", quantity, deviceCodes = Array.Empty<string>() } } };
        var versions = new[] { await Version(f, first), await Version(f, second) };
        var results = await System.Threading.Tasks.Task.WhenAll(
            f.Staff.PutAsJsonAsync(Root + "/" + first + "/stock-fulfillment", PlanBody(versions[0], 1)),
            f.ForeignStaff.PutAsJsonAsync(Root + "/" + second + "/stock-fulfillment", PlanBody(versions[1], 1)));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        var winner = results[0].IsSuccessStatusCode ? first : second;
        var loser = winner == first ? second : first;
        var winnerClient = winner == first ? f.Staff : f.ForeignStaff;
        var loserClient = loser == first ? f.Staff : f.ForeignStaff;
        foreach (var response in results) response.Dispose();
        await Expect(await winnerClient.PutAsJsonAsync(Root + "/" + winner + "/stock-fulfillment", PlanBody(await Version(f, winner), 0)));
        await Expect(await loserClient.PutAsJsonAsync(Root + "/" + loser + "/stock-fulfillment", PlanBody(await Version(f, loser), 1.5m)));
        await f.InDb(async db => Assert.Equal(1.5m, await db.Set<ProcurementStockReservation>().SumAsync(r => r.Quantity - r.ConsumedQuantity)));
    }

    [PostgreSqlFact]
    public async Task Invalid_assignment_in_a_multi_task_split_rolls_back_every_task_line_version_and_event()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var created = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new { eventId = Guid.NewGuid(), externalCode = "SPLIT-ATOMIC", sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = "Atomic split", requestingDepartmentCode = "PB_TARGET", sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z", lines = new[] { "L1", "L2" }.Select(sourceLineCode => new {
                    sourceLineCode, kind = "Equipment", description = "Printer", quantity = 2, unit = "CAI", categoryCode = "CAT_ROLE" }) } }));
        var parent = created.GetProperty("displayCode").GetString()!;
        var version = await Version(f, parent);
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parent + "/split", new {
            requestId = Guid.NewGuid(), version, tasks = new[] {
                new { title = "Valid first", sourceLineCodes = new[] { "L1" }, assigneeAccountCode = "TK_STAFF" },
                new { title = "Invalid second", sourceLineCodes = new[] { "L2" }, assigneeAccountCode = "TK_DEPARTMENT" }
            }
        }), HttpStatusCode.BadRequest);
        var detail = await Read(await f.Manager.GetAsync(Root + "/" + parent));
        Assert.Empty(detail.GetProperty("tasks").EnumerateArray());
        Assert.Equal(version, detail.GetProperty("summary").GetProperty("version").GetInt32());
        await f.InDb(async db => {
            Assert.Empty(await db.Set<ProcurementRequest>().Where(r => r.ParentRequestId != null).ToArrayAsync());
            Assert.Empty(await db.Set<ProcurementRequestEvent>().Where(e => e.Action == "REQUEST_SPLIT").ToArrayAsync());
        });
    }

    [PostgreSqlFact]
    public async Task A_shared_material_issue_cannot_be_edited_or_posted_by_an_employee_who_lost_one_source_assignment()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await SeedMaterialStock(f, 4);
        var first = await Task(f, "ASSIGN-MAT-A", 2, material: true);
        var second = await Task(f, "ASSIGN-MAT-B", 2, material: true);
        await Plan(f, first, ("L1", 2, [])); await Plan(f, second, ("L1", 2, []));
        var issue = await Create(f, "MaterialIssue", [Line(first, await Version(f, first), 2), Line(second, await Version(f, second), 2)]);
        await Expect(await f.Staff.PutAsJsonAsync("/api/v1/materials/documents/" + issue, new { requestId = Guid.NewGuid(), version = 1,
            kind = "Issue", reason = "Rewrite linked sources", targetDepartmentCode = "PB_TARGET", lines = new[] { new { materialCode = "MAT-PLAN", quantity = 1 } } }), HttpStatusCode.Conflict);
        await f.InDb(async db => {
            var account = await db.Accounts.SingleAsync(a => a.AccountCode == "TK_FOREIGN");
            (await db.UserProfiles.SingleAsync(p => p.Id == account.UserProfileId)).DepartmentId = (await db.Departments.SingleAsync(d => d.Code == "PB_TEST")).Id;
            await db.SaveChangesAsync();
        });
        await SourceRequestAssignmentTests.Assign(f, second, "TK_FOREIGN");
        var action = new { requestId = Guid.NewGuid(), version = 1 };
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/post", action), HttpStatusCode.Forbidden);
        await Expect(await f.ForeignStaff.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/post", action), HttpStatusCode.Forbidden);
        await SourceRequestAssignmentTests.Assign(f, second);
        await PostMaterial(f, issue);
        var receive = new { requestId = Guid.NewGuid(), version = 2 };
        await Expect(await f.Receiver.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/receive", receive), HttpStatusCode.NotFound);
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/receive", receive));
        await Expect(await f.Department.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/receive", receive));
        foreach (var task in new[] { first, second })
            Assert.Equal("Completed", (await Read(await f.Staff.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task Cancelling_a_shared_material_issue_preserves_commitments_and_replacement_consumes_them_only_once()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await SeedMaterialStock(f, 4);
        var first = await Task(f, "CANCEL-MAT-A", 2, material: true);
        var second = await Task(f, "CANCEL-MAT-B", 2, material: true);
        await Plan(f, first, ("L1", 2, [])); await Plan(f, second, ("L1", 2, []));
        var issue = await Create(f, "MaterialIssue", [Line(first, await Version(f, first), 2), Line(second, await Version(f, second), 2)]);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/cancel", new { requestId = Guid.NewGuid(), version = 1, reason = "Replace" }));
        await f.InDb(async db => Assert.All(await db.Set<ProcurementStockReservation>().ToArrayAsync(), r => Assert.Equal(0, r.ConsumedQuantity)));
        issue = await Create(f, "MaterialIssue", [Line(first, await Version(f, first), 2), Line(second, await Version(f, second), 2)]);
        var post = new { requestId = Guid.NewGuid(), version = 1 };
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/post", post));
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents/" + issue + "/post", post));
        await f.InDb(async db => Assert.All(await db.Set<ProcurementStockReservation>().ToArrayAsync(), r => Assert.Equal(2, r.ConsumedQuantity)));
        foreach (var task in new[] { first, second }) {
            var detail = await Read(await f.Staff.GetAsync(Root + "/" + task));
            Assert.NotEqual("Completed", detail.GetProperty("summary").GetProperty("status").GetString());
            var row = (await Read(await f.Staff.GetAsync(Root + "/" + task + "/stock"))).GetProperty("materialLines")[0];
            Assert.Equal(0, row.GetProperty("receivedQuantity").GetDecimal());
            Assert.Equal(0, row.GetProperty("remainingPurchaseQuantity").GetDecimal());
        }
    }

    [PostgreSqlFact]
    public async Task Procurement_holds_block_repair_maintenance_and_direct_source_substitution_until_released()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var first = await Task(f, "GUARDED-SOURCE");
        var other = await Task(f, "SUBSTITUTE-SOURCE");
        await Plan(f, first, ("L1", 1, ["TB-ROLE-001"]));
        await Plan(f, other, ("L1", 1, ["TB-ROLE-002"]));
        foreach (var type in new[] { "Maintenance", "Repair" }) {
            var response = await f.Staff.PostAsJsonAsync("/api/v1/service-orders", new { requestId = Guid.NewGuid(), orderType = type,
                items = new[] { new { deviceCode = "TB-ROLE-001", executionMethod = "OnSite", outsideDamageSession = type == "Repair" } } });
            var error = await Read(response, HttpStatusCode.Conflict);
            Assert.Equal("DEVICE_BUSY", error.GetProperty("code").GetString());
        }
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", new {
            sourceRequestCode = other, sourceDepartmentCode = "PB_TEST", targetDepartmentCode = "PB_TARGET", targetResponsibleAccountCode = "TK_DEPARTMENT", reason = "Wrong source",
            items = new[] { new { deviceCode = "TB-ROLE-001", sourceLineCode = "L1" } } }), HttpStatusCode.Conflict);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers/recovery-orders", new {
            requestId = Guid.NewGuid(), sourceDepartmentCode = "PB_TARGET", targetResponsibleAccountCode = "TK_STAFF", reason = "Cannot recover reserved equipment",
            items = new[] { new { deviceCode = "TB-ROLE-001" } } }), HttpStatusCode.Conflict);
        await Plan(f, first, ("L1", 0, []));
        await f.InDb(async db => Assert.Single(await db.DeviceOperationHolds.ToArrayAsync()));
        await Plan(f, other, ("L1", 1, ["TB-ROLE-001"]));
        await f.InDb(async db => Assert.Equal("TB-ROLE-001", Assert.Single(await db.DeviceOperationHolds.ToArrayAsync()).DeviceCode));
    }
}

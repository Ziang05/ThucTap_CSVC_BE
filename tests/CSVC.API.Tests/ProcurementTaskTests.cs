using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.ProcurementRequests;
using Microsoft.EntityFrameworkCore;

namespace CSVC.API.Tests;

public sealed class ProcurementTaskTests
{
    private const string Root = "/api/v1/procurement-requests";
    private static Task<JsonElement> Read(HttpResponseMessage r, HttpStatusCode status = HttpStatusCode.OK)
        => SourceRequestAssignmentTests.Read(r, status);
    private static async Task Expect(HttpResponseMessage r, HttpStatusCode status = HttpStatusCode.NoContent)
    { using (r) Assert.True(r.StatusCode == status, await r.Content.ReadAsStringAsync()); }
    private static Task<int> Version(EquipmentStaffWorkflowTests.Fixture f, string code) => SourceRequestAssignmentTests.Version(f, code);
    private static object Payload(bool mixed) => new
    {
        requestType = "Purchase", title = "Multiple groups", requestingDepartmentCode = "PB_TARGET", sourceStatus = "Submitted",
        createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z",
        lines = new[] {
            new { sourceLineCode = "L1", kind = "Equipment", description = "Equipment", quantity = 1, unit = "Cai", categoryCode = (string?)"CAT_ROLE" },
            new { sourceLineCode = "L2", kind = mixed ? "Material" : "Equipment", description = "Second group", quantity = 1, unit = "Cai", categoryCode = mixed ? null : "CAT_ROLE" },
            new { sourceLineCode = "L3", kind = mixed ? "Service" : "Equipment", description = "Third group", quantity = 1, unit = "Cai", categoryCode = mixed ? null : "CAT_ROLE" }
        }
    };
    private static async Task<string> Create(EquipmentStaffWorkflowTests.Fixture f, string external, bool mixed)
        => (await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new { eventId = Guid.NewGuid(), externalCode = external,
            sourceVersion = 1, action = "Create", request = Payload(mixed) }))).GetProperty("displayCode").GetString()!;
    private static async Task<string[]> Split(EquipmentStaffWorkflowTests.Fixture f, string code)
    {
        var command = new { requestId = Guid.NewGuid(), version = await Version(f, code), tasks = new[] {
            new { title = "Combined groups", sourceLineCodes = new[] { "L1", "L2" } },
            new { title = "Other work", sourceLineCodes = new[] { "L3" } }
        } };
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + code + "/split", command));
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + code + "/split", command));
        var parent = await Read(await f.Manager.GetAsync(Root + "/" + code));
        return parent.GetProperty("tasks").EnumerateArray().Select(t => t.GetProperty("displayCode").GetString()!).ToArray();
    }

    [PostgreSqlFact]
    public async Task Split_requires_complete_disjoint_scope_and_supports_multiple_kinds_in_one_task()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var code = await Create(f, "SPLIT-MIXED", true);
        foreach (var lines in new[] { new[] { "L1" }, new[] { "L1", "L1", "L3" }, new[] { "L1", "L2", "UNKNOWN" } })
            await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + code + "/split", new { requestId = Guid.NewGuid(), version = await Version(f, code),
                tasks = new[] { new { title = "Invalid", sourceLineCodes = lines } } }), HttpStatusCode.BadRequest);
        var codes = await Split(f, code);
        Assert.Equal(2, codes.Length);
        var combined = await Read(await f.Manager.GetAsync(Root + "/" + codes[0]));
        Assert.Equal(new[] { "Equipment", "Material" }, combined.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("kind").GetString()).ToArray());
        Assert.Equal(code, combined.GetProperty("summary").GetProperty("parentRequestCode").GetString());
        var parentList = await Read(await f.Manager.GetAsync(Root));
        Assert.Equal(1, parentList.GetProperty("totalCount").GetInt32());
        var parent = Assert.Single(parentList.GetProperty("items").EnumerateArray());
        Assert.Equal(2, parent.GetProperty("totalTasks").GetInt32());
        Assert.Equal(0, parent.GetProperty("assignedTasks").GetInt32());
        Assert.Equal(2, (await Read(await f.Manager.GetAsync(Root + "?tasksOnly=true"))).GetProperty("totalCount").GetInt32());
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + code + "/assignment", new { requestId = Guid.NewGuid(), version = await Version(f, code), assigneeAccountCode = "TK_STAFF" }), HttpStatusCode.Conflict);
        await f.InDb(async db => {
            Assert.Equal(3, await db.Set<ProcurementRequest>().CountAsync());
            Assert.Single(await db.Set<ProcurementRequestEvent>().Where(e => e.Action == "REQUEST_SPLIT").ToArrayAsync());
        });
    }

    [PostgreSqlFact]
    public async Task Tasks_have_independent_owners_documents_and_completion_with_live_parent_progress()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await f.InDb(async db => {
            var foreign = await db.Accounts.SingleAsync(a => a.AccountCode == "TK_FOREIGN");
            (await db.UserProfiles.SingleAsync(p => p.Id == foreign.UserProfileId)).DepartmentId = (await db.Departments.SingleAsync(d => d.Code == "PB_TEST")).Id;
            await db.SaveChangesAsync();
        });
        var code = await Create(f, "TASK-FLOW", false);
        var tasks = await Split(f, code);
        await SourceRequestAssignmentTests.Assign(f, tasks[0]);
        await SourceRequestAssignmentTests.Assign(f, tasks[1]);
        Assert.Equal(2, (await Read(await f.Staff.GetAsync(Root + "?tasksOnly=true"))).GetProperty("totalCount").GetInt32());
        await SourceRequestAssignmentTests.Assign(f, tasks[1], "TK_FOREIGN");
        Assert.Equal(1, (await Read(await f.Staff.GetAsync(Root + "?tasksOnly=true"))).GetProperty("totalCount").GetInt32());
        await Expect(await f.Staff.GetAsync(Root + "/" + tasks[1]), HttpStatusCode.NotFound);
        await Expect(await f.ForeignStaff.GetAsync(Root + "/" + tasks[0]), HttpStatusCode.NotFound);
        var stock = await Read(await f.Staff.GetAsync(Root + "/" + tasks[0] + "/stock"));
        Assert.True(stock.GetProperty("canAllocate").GetBoolean());
        await Read(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", new { sourceRequestCode = tasks[0], sourceDepartmentCode = "PB_TEST", targetDepartmentCode = "PB_TARGET",
            targetResponsibleAccountCode = "TK_DEPARTMENT", reason = "Task allocation", items = new[] {
                new { sourceLineCode = "L1", deviceCode = "TB-ROLE-001" }, new { sourceLineCode = "L2", deviceCode = "TB-ROLE-002" }
            } }), HttpStatusCode.Created);
        await Expect(await f.Department.PostAsJsonAsync(Root + "/" + tasks[0] + "/receive", new { requestId = Guid.NewGuid(), version = await Version(f, tasks[0]), receivedInFull = true,
            items = new[] { new { deviceCode = "TB-ROLE-001", condition = "Good" }, new { deviceCode = "TB-ROLE-002", condition = "Good" } } }));
        var parent = (await Read(await f.Manager.GetAsync(Root + "/" + code))).GetProperty("summary");
        Assert.Equal(2, parent.GetProperty("assignedTasks").GetInt32());
        Assert.Equal(1, parent.GetProperty("completedTasks").GetInt32());
        Assert.Equal("InProgress", parent.GetProperty("status").GetString());
        Assert.Empty((await Read(await f.Manager.GetAsync(Root + "/" + tasks[1]))).GetProperty("documents").EnumerateArray());
        await Expect(await f.ForeignStaff.PostAsJsonAsync(Root + "/" + tasks[1] + "/complete", new { version = await Version(f, tasks[1]), failureReason = "Unable to fulfill" }));
        var filtered = await Read(await f.Manager.GetAsync(Root + "?status=Completed"));
        var completed = Assert.Single(filtered.GetProperty("items").EnumerateArray());
        Assert.Equal(2, completed.GetProperty("completedTasks").GetInt32());
        Assert.Equal("Completed", completed.GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task Mixed_task_receives_equipment_and_materials_together_without_completing_other_tasks()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var parent = await Create(f, "TASK-MIXED-DELIVERY", true);
        var tasks = await Split(f, parent);
        var code = tasks[0]; await SourceRequestAssignmentTests.Assign(f, code);
        const string materialRoot = "/api/v1/materials";
        await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/units", new { code = "CAI", name = "Cai", decimalPlaces = 0 }));
        await Read(await f.Staff.PostAsJsonAsync(materialRoot, new { code = "VT-TASK", name = "Task material", unitCode = "CAI", kind = "Material" }));
        var stock = await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/documents", new { requestId = Guid.NewGuid(), kind = "Receipt", reason = "Stock", reference = "Supplier delivery",
            lines = new[] { new { materialCode = "VT-TASK", quantity = 5, condition = "New" } } }));
        await Expect(await f.Staff.PostAsJsonAsync(materialRoot + "/documents/" + stock.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = stock.GetProperty("summary").GetProperty("version").GetInt32() }));
        var issue = await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/documents", new { requestId = Guid.NewGuid(), kind = "Issue", reason = "Task material handover", requestCode = code,
            lines = new[] { new { materialCode = "VT-TASK", quantity = 1, condition = "New", sourceLineCode = "L2" } } }));
        var issueRoute = materialRoot + "/documents/" + issue.GetProperty("summary").GetProperty("code").GetString();
        await Expect(await f.Staff.PostAsJsonAsync(issueRoute + "/post", new { requestId = Guid.NewGuid(), version = issue.GetProperty("summary").GetProperty("version").GetInt32() }));
        await Read(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", new { sourceRequestCode = code, sourceDepartmentCode = "PB_TEST", targetDepartmentCode = "PB_TARGET",
            targetResponsibleAccountCode = "TK_DEPARTMENT", reason = "Mixed task delivery", items = new[] { new { sourceLineCode = "L1", deviceCode = "TB-ROLE-001" } } }), HttpStatusCode.Created);
        var currentIssue = await Read(await f.Department.GetAsync(issueRoute));
        await Expect(await f.Department.PostAsJsonAsync(issueRoute + "/receive", new { requestId = Guid.NewGuid(), version = currentIssue.GetProperty("summary").GetProperty("version").GetInt32(),
            devices = new[] { new { deviceCode = "TB-ROLE-001", condition = "Good" } } }));
        Assert.Equal("Completed", (await Read(await f.Manager.GetAsync(Root + "/" + code))).GetProperty("summary").GetProperty("status").GetString());
        var progress = (await Read(await f.Manager.GetAsync(Root + "/" + parent))).GetProperty("summary");
        Assert.Equal(1, progress.GetProperty("completedTasks").GetInt32());
        Assert.Equal("InProgress", progress.GetProperty("status").GetString());
        Assert.Equal("Received", (await Read(await f.Manager.GetAsync(Root + "/" + tasks[1]))).GetProperty("summary").GetProperty("status").GetString());
    }

    [PostgreSqlFact]
    public async Task Source_updates_freeze_tasks_until_review_and_cancellation_closes_all_unexecuted_tasks()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var code = await Create(f, "TASK-UPDATE", false);
        var tasks = await Split(f, code);
        await SourceRequestAssignmentTests.Assign(f, tasks[0]);
        var updated = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new { eventId = Guid.NewGuid(), externalCode = "TASK-UPDATE", sourceVersion = 2, action = "Update", request = Payload(false) }));
        Assert.Equal("NeedsReview", updated.GetProperty("outcome").GetString());
        Assert.True((await Read(await f.Staff.GetAsync(Root + "/" + tasks[0]))).GetProperty("summary").GetProperty("requiresReview").GetBoolean());
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + tasks[0] + "/track-purchase", new { requestId = Guid.NewGuid(), version = await Version(f, tasks[0]) }), HttpStatusCode.Conflict);
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + code + "/review-source-update", new { version = await Version(f, code), reason = "Retain agreed task scopes" }));
        Assert.False((await Read(await f.Staff.GetAsync(Root + "/" + tasks[0]))).GetProperty("summary").GetProperty("requiresReview").GetBoolean());
        await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new { eventId = Guid.NewGuid(), externalCode = "TASK-UPDATE", sourceVersion = 3, action = "Cancel", reason = "Source withdrawn" }));
        foreach (var task in tasks)
            Assert.Equal("Cancelled", (await Read(await f.Manager.GetAsync(Root + "/" + task))).GetProperty("summary").GetProperty("status").GetString());
    }
}

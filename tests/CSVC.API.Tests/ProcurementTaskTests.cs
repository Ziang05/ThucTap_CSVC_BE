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
    public async Task Missing_purchase_catalogs_allow_split_and_tracking_then_use_catalogs_created_before_the_first_receipt()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var created = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new {
            eventId = Guid.NewGuid(), externalCode = "DEFER-CATALOG", sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = "New equipment and supplies", requestingDepartmentCode = "PB_TARGET", sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z", lines = new[] {
                    new { sourceLineCode = "E1", kind = "Equipment", description = "New printer type", quantity = 1, unit = "CAI", categoryCode = "EXTERNAL-PRINTER" },
                    new { sourceLineCode = "M1", kind = "Material", description = "New paper type", quantity = 1, unit = "CAI", categoryCode = "EXTERNAL-PAPER" }
                } }
        }));
        Assert.Equal("Applied", created.GetProperty("outcome").GetString());
        var parentCode = created.GetProperty("displayCode").GetString()!;
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parentCode + "/split", new {
            requestId = Guid.NewGuid(), version = await Version(f, parentCode),
            tasks = new[] { new { title = "New printer and paper", sourceLineCodes = new[] { "E1", "M1" } } }
        }));
        var parent = await Read(await f.Manager.GetAsync(Root + "/" + parentCode));
        var code = parent.GetProperty("tasks")[0].GetProperty("displayCode").GetString()!;
        await SourceRequestAssignmentTests.Assign(f, code);
        var stock = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        Assert.True(stock.GetProperty("lines")[0].GetProperty("catalogMissing").GetBoolean());
        Assert.True(stock.GetProperty("materialLines")[0].GetProperty("catalogMissing").GetBoolean());
        Assert.False(stock.GetProperty("canAllocate").GetBoolean());
        await PurchaseTrackingTests.Track(f, code);
        await Read(await f.Staff.PostAsJsonAsync("/api/v1/device-categories", new { displayCode = "NEW-PRINTER", name = "New printer type (edited)" }), HttpStatusCode.Created);
        await Read(await f.Staff.PostAsJsonAsync("/api/v1/suppliers", new { displayCode = "NEW-SUPPLIER", name = "Supplier" }), HttpStatusCode.Created);
        var receipt = await Read(await f.Staff.PostAsJsonAsync("/api/v1/device-receipts", new {
            sourceRequestCode = code, supplierCode = "NEW-SUPPLIER", requestingDepartmentCode = "PB_TARGET", deliveryDate = "2026-10-21", deliveryBatch = "1",
            items = new[] { new { sourceLineCode = "E1", deviceCode = "NEW-PRINTER-1", categoryCode = "NEW-PRINTER", name = "Printer" } }
        }), HttpStatusCode.Created);
        var receiptRoute = "/api/v1/device-receipts/" + receipt.GetProperty("receiptCode").GetString();
        await Expect(await f.Manager.PostAsync(receiptRoute + "/approve", null));
        await Expect(await f.Staff.PostAsync(receiptRoute + "/complete", null));
        Assert.Equal("TrackingPurchase", (await Read(await f.Staff.GetAsync(Root + "/" + code))).GetProperty("summary").GetProperty("status").GetString());
        const string materials = "/api/v1/materials";
        await Read(await f.Staff.PostAsJsonAsync(materials + "/units", new { code = "CAI", name = "Piece", decimalPlaces = 0 }));
        await Read(await f.Staff.PostAsJsonAsync(materials, new { code = "NEW-PAPER", name = "New paper type (edited)", unitCode = "CAI", kind = "Material" }));
        var materialReceipt = await Read(await f.Staff.PostAsJsonAsync(materials + "/documents", new {
            requestId = Guid.NewGuid(), kind = "Receipt", requestCode = code, reason = "New material arrival",
            lines = new[] { new { sourceLineCode = "M1", materialCode = "NEW-PAPER", quantity = 1, condition = "New" } }
        }));
        await Expect(await f.Staff.PostAsJsonAsync(materials + "/documents/" + materialReceipt.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = materialReceipt.GetProperty("summary").GetProperty("version").GetInt32() }));
        var task = await Read(await f.Staff.GetAsync(Root + "/" + code));
        Assert.Equal("AwaitingHandover", task.GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal("NEW-PRINTER", task.GetProperty("lines")[0].GetProperty("categoryCode").GetString());
        Assert.False(task.GetProperty("lines")[0].GetProperty("catalogMissing").GetBoolean());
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
        var assigned = await Read(await f.Manager.GetAsync(Root + "?tasksOnly=true&assigned=true&pageSize=1"));
        Assert.Equal(1, assigned.GetProperty("totalCount").GetInt32());
        Assert.Equal(tasks[0], assigned.GetProperty("items")[0].GetProperty("displayCode").GetString());
        var unassigned = await Read(await f.Manager.GetAsync(Root + "?tasksOnly=true&unassigned=true&pageSize=1"));
        Assert.Equal(1, unassigned.GetProperty("totalCount").GetInt32());
        Assert.Equal(tasks[1], unassigned.GetProperty("items")[0].GetProperty("displayCode").GetString());
        await SourceRequestAssignmentTests.Assign(f, tasks[1]);
        Assert.Equal(2, (await Read(await f.Staff.GetAsync(Root + "?tasksOnly=true"))).GetProperty("totalCount").GetInt32());
        await SourceRequestAssignmentTests.Assign(f, tasks[1], "TK_FOREIGN");
        var filteredStaff = await Read(await f.Manager.GetAsync(Root + "?tasksOnly=true&assigneeAccountCode=%20tk_staff%20&pageSize=1"));
        Assert.Equal(1, filteredStaff.GetProperty("totalCount").GetInt32());
        Assert.Equal(tasks[0], Assert.Single(filteredStaff.GetProperty("items").EnumerateArray()).GetProperty("displayCode").GetString());
        Assert.Equal(0, (await Read(await f.Staff.GetAsync(Root + "?tasksOnly=true&assigneeAccountCode=TK_FOREIGN"))).GetProperty("totalCount").GetInt32());
        var options = await Read(await f.Manager.GetAsync(Root + "/task-assignees"));
        Assert.Equal(2, options.GetArrayLength());
        var personalOptions = await Read(await f.Staff.GetAsync(Root + "/task-assignees"));
        Assert.Equal("TK_STAFF", Assert.Single(personalOptions.EnumerateArray()).GetProperty("accountCode").GetString());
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
        await Expect(await f.ForeignStaff.PostAsJsonAsync(Root + "/" + tasks[1] + "/complete", new { version = await Version(f, tasks[1]), failureReason = "Unable to fulfill" }), HttpStatusCode.Conflict);
        var filtered = await Read(await f.Manager.GetAsync(Root + "?status=InProgress"));
        var completed = Assert.Single(filtered.GetProperty("items").EnumerateArray());
        Assert.Equal(1, completed.GetProperty("completedTasks").GetInt32());
        Assert.Equal("InProgress", completed.GetProperty("status").GetString());
        await f.InDb(async db =>
        {
            (await db.Set<ProcurementRequest>().SingleAsync(r => r.DisplayCode == tasks[1])).Status = ProcurementRequestStatus.Cancelled;
            await db.SaveChangesAsync();
        });
        var partlyCancelled = await Read(await f.Manager.GetAsync(Root + "/" + code));
        Assert.Equal("InProgress", partlyCancelled.GetProperty("summary").GetProperty("status").GetString());
        Assert.Empty((await Read(await f.Manager.GetAsync(Root + "?status=Completed"))).GetProperty("items").EnumerateArray());
    }

    [PostgreSqlFact]
    public async Task Parent_detail_shows_every_task_beyond_list_page_size_and_preserves_personal_detail_access()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var created = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new {
            eventId = Guid.NewGuid(), externalCode = "MANY-TASKS", sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = "Many independent tasks", requestingDepartmentCode = "PB_TARGET", sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z",
                lines = Enumerable.Range(1, 25).Select(i => new { sourceLineCode = $"L{i}", kind = "Equipment", description = $"Work {i}", quantity = 1, unit = "Cai", categoryCode = "CAT_ROLE" }) }
        }));
        var code = created.GetProperty("displayCode").GetString()!;
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + code + "/split", new {
            requestId = Guid.NewGuid(), version = await Version(f, code),
            tasks = Enumerable.Range(1, 25).Select(i => new { title = $"Task {i:00}", sourceLineCodes = new[] { $"L{i}" } })
        }));
        var parent = await Read(await f.Manager.GetAsync(Root + "/" + code));
        var allTasks = parent.GetProperty("tasks").EnumerateArray().ToArray();
        Assert.Equal(25, allTasks.Length);
        Assert.Equal(25, parent.GetProperty("summary").GetProperty("totalTasks").GetInt32());
        var ownedCode = allTasks[0].GetProperty("displayCode").GetString()!;
        await SourceRequestAssignmentTests.Assign(f, ownedCode);
        foreach (var actor in new[] { f.Manager, f.Department, f.Staff })
        {
            var detail = await Read(await actor.GetAsync(Root + "/" + code));
            var summaries = detail.GetProperty("tasks").EnumerateArray().ToArray();
            Assert.Equal(25, summaries.Length);
            Assert.Equal(actor == f.Staff ? 1 : 25, summaries.Count(t => t.GetProperty("canViewDetail").GetBoolean()));
        }
        var taskPage = await Read(await f.Manager.GetAsync(Root + "?tasksOnly=true&pageSize=20"));
        Assert.Equal(25, taskPage.GetProperty("totalCount").GetInt32());
        Assert.Equal(20, taskPage.GetProperty("items").GetArrayLength());
        await Expect(await f.Staff.GetAsync(Root + "/" + allTasks[1].GetProperty("displayCode").GetString()), HttpStatusCode.NotFound);
    }

    [PostgreSqlTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Material_tasks_follow_receipt_and_issue_documents_without_manual_status_changes(int lineCount)
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var created = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new {
            eventId = Guid.NewGuid(), externalCode = "MATERIAL-AUTO", sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = "Material workflow", requestingDepartmentCode = "PB_TARGET", sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z",
                lines = Enumerable.Range(1, lineCount).Select(i => new { sourceLineCode = $"M{i}", kind = "Material", description = $"Material {i}", quantity = 1, unit = "CAI" }) }
        }));
        var parentCode = created.GetProperty("displayCode").GetString()!;
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + parentCode + "/split", new {
            requestId = Guid.NewGuid(), version = await Version(f, parentCode),
            tasks = new[] { new { title = "All materials", sourceLineCodes = Enumerable.Range(1, lineCount).Select(i => $"M{i}").ToArray() } }
        }));
        var parent = await Read(await f.Manager.GetAsync(Root + "/" + parentCode));
        var code = parent.GetProperty("tasks")[0].GetProperty("displayCode").GetString()!;
        await SourceRequestAssignmentTests.Assign(f, code);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + code + "/status", new { version = await Version(f, code), status = "InProgress" }), HttpStatusCode.Conflict);
        await Expect(await f.Manager.PostAsJsonAsync(Root + "/" + code + "/status", new { version = await Version(f, code), status = "InProgress" }), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + code + "/complete", new { version = await Version(f, code), failureReason = "No manual shortcut" }), HttpStatusCode.Conflict);
        const string materialRoot = "/api/v1/materials";
        await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/units", new { code = "CAI", name = "Piece", decimalPlaces = 0 }));
        foreach (var i in Enumerable.Range(1, lineCount))
            await Read(await f.Staff.PostAsJsonAsync(materialRoot, new { code = $"VT-AUTO-{i}", name = $"Material {i}", unitCode = "CAI", kind = "Material" }));
        async Task<JsonElement> Document(string kind) => await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/documents", new {
            requestId = Guid.NewGuid(), kind, requestCode = code, reason = "Automatic request lifecycle",
            lines = Enumerable.Range(1, lineCount).Select(i => new { materialCode = $"VT-AUTO-{i}", sourceLineCode = $"M{i}", quantity = 1, condition = "New" })
        }));
        async Task Post(JsonElement document) => await Expect(await f.Staff.PostAsJsonAsync(materialRoot + "/documents/" + document.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = document.GetProperty("summary").GetProperty("version").GetInt32() }));
        async Task<string?> Status() => (await Read(await f.Manager.GetAsync(Root + "/" + code))).GetProperty("summary").GetProperty("status").GetString();
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + code + "/track-purchase", new { requestId = Guid.NewGuid(), version = await Version(f, code) }));
        var receipt = await Document("Receipt");
        Assert.Equal("TrackingPurchase", await Status());
        await Post(receipt);
        Assert.Equal("AwaitingHandover", await Status());
        var issue = await Document("Issue");
        await Post(issue);
        Assert.Equal("AwaitingReceipt", await Status());
        var issueRoute = materialRoot + "/documents/" + issue.GetProperty("summary").GetProperty("code").GetString();
        var posted = await Read(await f.Department.GetAsync(issueRoute));
        await Expect(await f.Department.PostAsJsonAsync(issueRoute + "/receive", new { requestId = Guid.NewGuid(), version = posted.GetProperty("summary").GetProperty("version").GetInt32() }));
        Assert.Equal("Completed", await Status());
        var completedParent = await Read(await f.Manager.GetAsync(Root + "/" + parentCode));
        Assert.Equal("Completed", completedParent.GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal(1, completedParent.GetProperty("summary").GetProperty("completedTasks").GetInt32());
    }

    [PostgreSqlFact]
    public async Task Material_stock_preserves_decimals_and_shared_balance_then_completes_only_after_recipient_confirmation()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        const string materialRoot = "/api/v1/materials";
        await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/units", new { code = "MET", name = "Metre", decimalPlaces = 2 }));
        await Read(await f.Staff.PostAsJsonAsync(materialRoot, new { code = "VT-CABLE", name = "Cable", unitCode = "MET", kind = "Material" }));
        async Task<JsonElement> Document(string kind, string? requestCode, object[] lines) => await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/documents", new {
            requestId = Guid.NewGuid(), kind, requestCode, reference = "Supplier delivery", reason = "Decimal material workflow", lines
        }));
        async Task Post(JsonElement doc) => await Expect(await f.Staff.PostAsJsonAsync(materialRoot + "/documents/" + doc.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = doc.GetProperty("summary").GetProperty("version").GetInt32() }));
        await Post(await Document("Receipt", null, [new { materialCode = "VT-CABLE", quantity = 1.5m, condition = "New" }]));
        var source = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new {
            eventId = Guid.NewGuid(), externalCode = "MATERIAL-STOCK", sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = "Cable in two groups", requestingDepartmentCode = "PB_TARGET", sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z",
                lines = Enumerable.Range(1, 2).Select(i => new { sourceLineCode = $"M{i}", kind = "Material", description = "Cable", quantity = 1.25m, unit = "MET" }) }
        }));
        var code = source.GetProperty("displayCode").GetString()!;
        await SourceRequestAssignmentTests.Assign(f, code);
        var stock = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        Assert.False(stock.GetProperty("canAllocate").GetBoolean());
        var rows = stock.GetProperty("materialLines").EnumerateArray().ToArray();
        Assert.All(rows, r => Assert.Equal("VT-CABLE", r.GetProperty("materialCode").GetString()));
        Assert.All(rows, r => Assert.Equal(1.5m, r.GetProperty("stockQuantity").GetDecimal()));
        Assert.Equal(1.25m, rows[0].GetProperty("availableQuantity").GetDecimal());
        Assert.Equal(0.25m, rows[1].GetProperty("availableQuantity").GetDecimal());
        Assert.Equal(1m, rows[1].GetProperty("missingQuantity").GetDecimal());
        var receiptLines = new object[] { new { materialCode = "VT-CABLE", sourceLineCode = "M2", quantity = 0.4m, condition = "New" } };
        await Expect(await f.Staff.PostAsJsonAsync(materialRoot + "/documents", new { requestId = Guid.NewGuid(), kind = "Receipt", requestCode = code,
            reason = "Tracking required", lines = receiptLines }), HttpStatusCode.Conflict);
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + code + "/track-purchase", new { requestId = Guid.NewGuid(), version = await Version(f, code) }));
        await Post(await Document("Receipt", code, receiptLines));
        Assert.Equal("TrackingPurchase", (await Read(await f.Manager.GetAsync(Root + "/" + code))).GetProperty("summary").GetProperty("status").GetString());
        stock = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        Assert.False(stock.GetProperty("canAllocate").GetBoolean());
        Assert.Equal(0.6m, stock.GetProperty("materialLines")[1].GetProperty("missingQuantity").GetDecimal());
        await Post(await Document("Receipt", code, [new { materialCode = "VT-CABLE", sourceLineCode = "M2", quantity = 0.6m, condition = "New" }]));
        Assert.Equal("AwaitingHandover", (await Read(await f.Manager.GetAsync(Root + "/" + code))).GetProperty("summary").GetProperty("status").GetString());
        stock = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        Assert.True(stock.GetProperty("canAllocate").GetBoolean());
        var issue = await Document("Issue", code, Enumerable.Range(1, 2).Select(i => (object)new {
            materialCode = "VT-CABLE", sourceLineCode = $"M{i}", quantity = 1.25m, condition = "New"
        }).ToArray());
        await Post(issue);
        Assert.Equal("AwaitingReceipt", (await Read(await f.Manager.GetAsync(Root + "/" + code))).GetProperty("summary").GetProperty("status").GetString());
        var route = materialRoot + "/documents/" + issue.GetProperty("summary").GetProperty("code").GetString();
        var detail = await Read(await f.Department.GetAsync(route));
        Assert.True(detail.GetProperty("canReceive").GetBoolean());
        var confirm = new { requestId = Guid.NewGuid(), version = detail.GetProperty("summary").GetProperty("version").GetInt32() };
        await Expect(await f.Manager.PostAsJsonAsync(route + "/receive", confirm), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/receive", confirm), HttpStatusCode.Forbidden);
        await Expect(await f.Department.PostAsJsonAsync(route + "/receive", confirm));
        Assert.Equal("Completed", (await Read(await f.Manager.GetAsync(Root + "/" + code))).GetProperty("summary").GetProperty("status").GetString());
    }

    [PostgreSqlTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Mixed_task_receives_each_branch_independently_without_completing_other_tasks(bool equipmentFirst, bool equipmentDocumentFirst)
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var parent = await Create(f, "TASK-MIXED-DELIVERY", true);
        var tasks = await Split(f, parent);
        var code = tasks[0]; await SourceRequestAssignmentTests.Assign(f, code);
        const string materialRoot = "/api/v1/materials";
        await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/units", new { code = "CAI", name = "Cai", decimalPlaces = 0 }));
        await Read(await f.Staff.PostAsJsonAsync(materialRoot, new { code = "VT-TASK", name = "Task material", unitCode = "CAI", kind = "Material" }));
        await Read(await f.Staff.PostAsJsonAsync(Root + "/" + code + "/catalogs", new { requestId = Guid.NewGuid(), version = await Version(f, code),
            lines = new[] { new { sourceLineCode = "L2", materialCode = "VT-TASK" } } }));
        var stock = await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/documents", new { requestId = Guid.NewGuid(), kind = "Receipt", reason = "Stock", reference = "Supplier delivery",
            lines = new[] { new { materialCode = "VT-TASK", quantity = 5, condition = "New" } } }));
        await Expect(await f.Staff.PostAsJsonAsync(materialRoot + "/documents/" + stock.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = stock.GetProperty("summary").GetProperty("version").GetInt32() }));
        var taskRoute = Root + "/" + code;
        async Task AssertTaskStatus(string expected) => Assert.Equal(expected,
            (await Read(await f.Department.GetAsync(taskRoute))).GetProperty("summary").GetProperty("status").GetString());
        async Task CreateEquipmentAllocation() => await Read(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", new {
            sourceRequestCode = code, sourceDepartmentCode = "PB_TEST", targetDepartmentCode = "PB_TARGET",
            targetResponsibleAccountCode = "TK_DEPARTMENT", reason = "Mixed task delivery",
            items = new[] { new { sourceLineCode = "L1", deviceCode = "TB-ROLE-001" } }
        }), HttpStatusCode.Created);
        if (equipmentDocumentFirst)
        {
            await CreateEquipmentAllocation();
            await AssertTaskStatus("AwaitingHandover");
        }
        var issue = await Read(await f.Staff.PostAsJsonAsync(materialRoot + "/documents", new { requestId = Guid.NewGuid(), kind = "Issue", reason = "Task material handover", requestCode = code,
            lines = new[] { new { materialCode = "VT-TASK", quantity = 1, condition = "New", sourceLineCode = "L2" } } }));
        var issueRoute = materialRoot + "/documents/" + issue.GetProperty("summary").GetProperty("code").GetString();
        await AssertTaskStatus("AwaitingHandover");
        var beforePosting = await Read(await f.Department.GetAsync(taskRoute));
        Assert.False(beforePosting.GetProperty("canConfirmMaterialReceipt").GetBoolean());
        Assert.False((await Read(await f.Department.GetAsync(issueRoute))).GetProperty("canReceive").GetBoolean());
        await Expect(await f.Staff.PostAsJsonAsync(issueRoute + "/post", new { requestId = Guid.NewGuid(), version = issue.GetProperty("summary").GetProperty("version").GetInt32() }));
        await AssertTaskStatus(equipmentDocumentFirst ? "AwaitingReceipt" : "AwaitingHandover");
        if (!equipmentDocumentFirst) await CreateEquipmentAllocation();
        await AssertTaskStatus("AwaitingReceipt");
        async Task ReceiveEquipment()
        {
            var current = await Read(await f.Department.GetAsync(taskRoute));
            var body = new { requestId = Guid.NewGuid(), version = current.GetProperty("summary").GetProperty("version").GetInt32(),
                receivedInFull = true, items = new[] { new { deviceCode = "TB-ROLE-001", condition = "Good" } } };
            await Expect(await f.Manager.PostAsJsonAsync(taskRoute + "/receive", body), HttpStatusCode.Forbidden);
            await Expect(await f.Staff.PostAsJsonAsync(taskRoute + "/receive", body), HttpStatusCode.Forbidden);
            await Expect(await f.Department.PostAsJsonAsync(taskRoute + "/receive", body));
            await Expect(await f.Department.PostAsJsonAsync(taskRoute + "/receive", body));
        }
        async Task ReceiveMaterials()
        {
            var currentIssue = await Read(await f.Department.GetAsync(issueRoute));
            Assert.True(currentIssue.GetProperty("canReceive").GetBoolean());
            var body = new { requestId = Guid.NewGuid(), version = currentIssue.GetProperty("summary").GetProperty("version").GetInt32() };
            await Expect(await f.Manager.PostAsJsonAsync(issueRoute + "/receive", body), HttpStatusCode.Forbidden);
            await Expect(await f.Staff.PostAsJsonAsync(issueRoute + "/receive", body), HttpStatusCode.Forbidden);
            await Expect(await f.Department.PostAsJsonAsync(issueRoute + "/receive", body));
            await Expect(await f.Department.PostAsJsonAsync(issueRoute + "/receive", body));
        }
        var ready = await Read(await f.Department.GetAsync(taskRoute));
        Assert.True(ready.GetProperty("canConfirmReceipt").GetBoolean());
        Assert.True(ready.GetProperty("canConfirmMaterialReceipt").GetBoolean());
        var staff = await Read(await f.Staff.GetAsync(taskRoute));
        Assert.False(staff.GetProperty("canConfirmReceipt").GetBoolean());
        Assert.False(staff.GetProperty("canConfirmMaterialReceipt").GetBoolean());
        if (equipmentFirst) await ReceiveEquipment(); else await ReceiveMaterials();
        var partial = await Read(await f.Department.GetAsync(taskRoute));
        Assert.Equal("AwaitingReceipt", partial.GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal(!equipmentFirst, partial.GetProperty("canConfirmReceipt").GetBoolean());
        Assert.Equal(equipmentFirst, partial.GetProperty("canConfirmMaterialReceipt").GetBoolean());
        Assert.Equal("Completed", partial.GetProperty("documents").EnumerateArray().Single(d => d.GetProperty("kind").GetString() == (equipmentFirst ? "Allocation" : "MaterialIssue")).GetProperty("status").GetString());
        Assert.Equal(0, (await Read(await f.Manager.GetAsync(Root + "/" + parent))).GetProperty("summary").GetProperty("completedTasks").GetInt32());
        if (equipmentFirst) await ReceiveMaterials(); else await ReceiveEquipment();
        var completed = await Read(await f.Department.GetAsync(taskRoute));
        Assert.False(completed.GetProperty("canConfirmReceipt").GetBoolean());
        Assert.False(completed.GetProperty("canConfirmMaterialReceipt").GetBoolean());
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

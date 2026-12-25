using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.Common;
using CSVC.Core.ProcurementRequests;
using CSVC.Core.DamageReports;
using CSVC.Core.Devices;
using CSVC.Core.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace CSVC.API.Tests;

public sealed class StandaloneRepairRequestTests
{
    private const string Requests = "/api/v1/repair-requests";
    private const string Orders = "/api/v1/service-orders";
    private const string Exports = "/api/v1/export-slips";

    [PostgreSqlFact]
    public async Task Department_request_can_retry_an_internal_failure_externally_and_manager_closes_it()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        await fixture.InDb(async db =>
        {
            db.Suppliers.Add(new Supplier { DisplayCode = "NCC-REPAIR", Name = "Repair facility" });
            await db.SaveChangesAsync();
        });

        Assert.Equal("TB-ROLE-003", (await fixture.Department.GetFromJsonAsync<JsonElement>(Requests + "/devices"))[0].GetProperty("code").GetString());
        Assert.Equal("TK_STAFF", (await fixture.Manager.GetFromJsonAsync<JsonElement>(Requests + "/assignees"))[0].GetProperty("code").GetString());
        var create = new
        {
            requestId = Guid.NewGuid(), title = "Repair department equipment",
            lines = new[] { new { deviceCode = "TB-ROLE-003", description = "Investigate intermittent faults." } }
        };
        var created = await Post(fixture.Department, Requests, create, HttpStatusCode.Created);
        var code = created.GetProperty("code").GetString();
        Assert.Equal(code, (await Post(fixture.Department, Requests, create, HttpStatusCode.Created)).GetProperty("code").GetString());
        var route = Requests + "/" + code;
        var detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        var initialLine = detail.GetProperty("lines")[0];
        var line = initialLine.GetProperty("id").GetGuid();
        Assert.Equal(JsonValueKind.Null, initialLine.GetProperty("task").ValueKind);
        Assert.True(initialLine.GetProperty("canAssign").GetBoolean());
        Assert.Equal(JsonValueKind.Null, initialLine.GetProperty("assignmentBlock").ValueKind);
        Assert.Empty((await fixture.Staff.GetFromJsonAsync<JsonElement>(Requests)).EnumerateArray());
        var assignment = new
        {
            version = detail.GetProperty("version").GetInt32(), lineIds = new[] { line }, assigneeCode = "TK_STAFF"
        };
        const string reports = "/api/v1/damage-reports";
        var report = await Post(fixture.Manager, reports, new
        {
            requestId = Guid.NewGuid(), deviceCode = "TB-ROLE-003", incidentType = "DAMAGE",
            incidentDescription = "Power failure"
        }, HttpStatusCode.Created);
        var reportCode = report.GetProperty("reportCode").GetString();
        var verified = await Post(fixture.Manager, reports + "/" + reportCode + "/verify", new
        {
            requestId = Guid.NewGuid(), expectedVersion = 1, outcome = "ConfirmedDamaged", reason = "Fault verified"
        });
        var sessionId = verified.GetProperty("damageSessionId").GetGuid();
        var unassigned = await fixture.Staff.GetFromJsonAsync<JsonElement>(Requests + "/tasks?openOnly=true&status=Unassigned");
        var unassignedRow = Assert.Single(unassigned.GetProperty("items").EnumerateArray());
        Assert.Equal(sessionId, unassignedRow.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, unassignedRow.GetProperty("assigneeCode").ValueKind);
        Assert.True(unassignedRow.GetProperty("canCreateRepair").GetBoolean());
        Assert.Empty(unassignedRow.GetProperty("orders").EnumerateArray());
        detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("lines")[0].GetProperty("task").ValueKind);
        var startRoute = route + "/tasks/" + sessionId + "/attempts";
        await Post(fixture.Staff, startRoute, new { requestId = Guid.NewGuid(), method = "OnSite" }, HttpStatusCode.NotFound);
        await Post(fixture.Manager, route + "/assignments", assignment, HttpStatusCode.NoContent);

        detail = await fixture.Staff.GetFromJsonAsync<JsonElement>(route);
        var task = detail.GetProperty("lines")[0].GetProperty("task");
        Assert.Equal(sessionId, task.GetProperty("id").GetGuid());
        Assert.Equal("TK_STAFF", task.GetProperty("assigneeCode").GetString());
        Assert.True(task.GetProperty("canStart").GetBoolean());
        await fixture.InDb(async db =>
            Assert.Equal(line, (await db.Set<DeviceDamageSession>().SingleAsync()).RepairRequestLineId));

        var duplicate = await Post(fixture.Department, Requests,
            new { requestId = Guid.NewGuid(), create.title, create.lines }, HttpStatusCode.Created);
        var duplicateRoute = Requests + "/" + duplicate.GetProperty("code").GetString();
        var duplicateDetail = await fixture.Manager.GetFromJsonAsync<JsonElement>(duplicateRoute);
        var duplicateLine = duplicateDetail.GetProperty("lines")[0];
        Assert.Equal("AlreadyAssigned", duplicateLine.GetProperty("assignmentBlock").GetString());
        await Post(fixture.Manager, duplicateRoute + "/assignments", new
        {
            version = duplicateDetail.GetProperty("version").GetInt32(),
            lineIds = new[] { duplicateLine.GetProperty("id").GetGuid() }, assigneeCode = "TK_STAFF"
        }, HttpStatusCode.Conflict);

        var internalAttempt = new { requestId = Guid.NewGuid(), method = "OnSite" };
        var internalCode = (await Post(fixture.Staff, startRoute, internalAttempt)).GetProperty("orderCode").GetString();
        Assert.Equal(internalCode, (await Post(fixture.Staff, startRoute, internalAttempt)).GetProperty("orderCode").GetString());
        var internalOrder = await fixture.Staff.GetFromJsonAsync<JsonElement>(Orders + "/" + internalCode);
        Assert.Equal("InProgress", internalOrder.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, internalOrder.GetProperty("sourceRequestCode").ValueKind);
        Assert.Equal(sessionId, internalOrder.GetProperty("items")[0].GetProperty("damageSessionId").GetGuid());
        await Post(fixture.Manager, route + "/close", new { version = 2, stopLineIds = new[] { line }, reason = "Open document" }, HttpStatusCode.Conflict);
        await Post(fixture.Staff, Orders + "/" + internalCode + "/results",
            Result(internalOrder, "Failed"), HttpStatusCode.NoContent);

        await fixture.InDb(async db =>
        {
            var teammate = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_FOREIGN");
            var owner = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_STAFF");
            var departmentId = (await db.UserProfiles.SingleAsync(x => x.Id == owner.UserProfileId)).DepartmentId;
            (await db.UserProfiles.SingleAsync(x => x.Id == teammate.UserProfileId)).DepartmentId = departmentId;
            await db.SaveChangesAsync();
        });
        var current = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        await Post(fixture.Manager, route + "/assignments", new
        {
            version = current.GetProperty("version").GetInt32(), lineIds = new[] { line },
            assigneeCodes = new[] { "TK_STAFF", "TK_FOREIGN" }
        }, HttpStatusCode.NoContent);
        var teammateTasks = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(Requests + "/tasks?search=TK_FOREIGN");
        Assert.Equal(2, Assert.Single(teammateTasks.GetProperty("items").EnumerateArray()).GetProperty("assignees").GetArrayLength());
        var teammateRequest = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(route);
        Assert.True(teammateRequest.GetProperty("lines")[0].GetProperty("task").GetProperty("canStart").GetBoolean());

        var externalCode = (await Post(fixture.ForeignStaff, startRoute, new { requestId = Guid.NewGuid(), method = "External" })).GetProperty("orderCode").GetString();
        var externalRoute = Orders + "/" + externalCode;
        var slip = await Post(fixture.Staff, Exports, new
        {
            requestId = Guid.NewGuid(), serviceOrderCode = externalCode, facilityCode = "NCC-REPAIR", itemNos = new[] { 1 }
        }, HttpStatusCode.Created);
        var slipCode = slip.GetProperty("displayCode").GetString();
        Assert.Equal("Success", slip.GetProperty("items")[0].GetProperty("result").GetString());
        Assert.Equal("TK_STAFF", slip.GetProperty("createdByAccountCode").GetString());
        Assert.Equal("TK_FOREIGN", (await fixture.Staff.GetFromJsonAsync<JsonElement>(externalRoute)).GetProperty("createdByAccountCode").GetString());
        var managerView = await fixture.Manager.GetFromJsonAsync<JsonElement>(externalRoute);
        Assert.False(managerView.GetProperty("items")[0].GetProperty("canExecute").GetBoolean());
        var awaitingReturn = await fixture.Staff.GetFromJsonAsync<JsonElement>(Requests + "/tasks?status=AwaitingReturn");
        var awaitingRow = Assert.Single(awaitingReturn.GetProperty("items").EnumerateArray());
        Assert.Equal(sessionId, awaitingRow.GetProperty("id").GetGuid());
        Assert.False(awaitingRow.GetProperty("canCreateRepair").GetBoolean());
        Assert.Equal("AwaitingReturn", awaitingRow.GetProperty("creationBlock").GetString());
        var attachedOrders = awaitingRow.GetProperty("orders").EnumerateArray().ToArray();
        Assert.Contains(attachedOrders, x => x.GetProperty("code").GetString() == internalCode
            && x.GetProperty("result").GetString() == "Failed");
        Assert.Contains(attachedOrders, x => x.GetProperty("code").GetString() == externalCode
            && x.GetProperty("method").GetString() == "External" && x.GetProperty("itemNo").GetInt32() == 1);
        var departmentTasks = await fixture.Department.GetFromJsonAsync<JsonElement>(Requests + "/tasks?openOnly=true");
        var departmentRow = Assert.Single(departmentTasks.GetProperty("items").EnumerateArray());
        Assert.False(departmentRow.GetProperty("canCreateRepair").GetBoolean());
        Assert.Equal("NoPermission", departmentRow.GetProperty("creationBlock").GetString());
        Assert.Equal(2, departmentRow.GetProperty("orders").GetArrayLength());
        var externalOrder = await fixture.Staff.GetFromJsonAsync<JsonElement>(externalRoute);
        await Post(fixture.Staff, externalRoute + "/results", Result(externalOrder, "Completed"), HttpStatusCode.Conflict);
        var returnInput = new
        {
            requestId = Guid.NewGuid(), exportSlipCode = slipCode, handoverPersonName = "Technician", receivedByAccountCode = "TK_STAFF",
            receivedAt = new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero),
            items = new[] { new { itemNo = 1, conditionAtReturn = "Good" } }
        };
        await Post(fixture.Manager, "/api/v1/export-return-slips", returnInput, HttpStatusCode.Forbidden);
        var inconsistent = new
        {
            returnInput.requestId, returnInput.exportSlipCode, returnInput.handoverPersonName,
            returnInput.receivedByAccountCode, returnInput.receivedAt,
            items = new[] { new { itemNo = 1, conditionAtReturn = "Damaged",
                serviceResult = new { result = "Completed", description = "Fixed" } } }
        };
        await Post(fixture.Staff, "/api/v1/export-return-slips", inconsistent, HttpStatusCode.Conflict);
        await fixture.InDb(async db =>
        {
            Assert.Null((await db.Set<DeviceDamageSession>().SingleAsync()).ClosedAt);
            Assert.Equal(DeviceCondition.Damaged, (await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-003")).Condition);
        });
        await fixture.InDb(async db =>
        {
            (await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-003")).Status = EntityStatus.Locked;
            await db.SaveChangesAsync();
        });
        await Post(fixture.ForeignStaff, "/api/v1/export-return-slips", returnInput, HttpStatusCode.Created);
        externalOrder = await fixture.Staff.GetFromJsonAsync<JsonElement>(externalRoute);
        await Post(fixture.Manager, externalRoute + "/results", Result(externalOrder, "Completed"), HttpStatusCode.Forbidden);
        await Post(fixture.Staff, externalRoute + "/results", Result(externalOrder, "Completed"), HttpStatusCode.NoContent);
        var finished = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(externalRoute);
        Assert.Equal("TK_STAFF", finished.GetProperty("items")[0].GetProperty("resultRecordedByAccountCode").GetString());

        detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        Assert.True(detail.GetProperty("canClose").GetBoolean());
        Assert.True(detail.GetProperty("lines")[0].GetProperty("task").GetProperty("sessionClosed").GetBoolean());
        var history = detail.GetProperty("lines")[0].GetProperty("attempts");
        Assert.Equal(2, history.GetArrayLength());
        Assert.Equal("Completed", history[0].GetProperty("result").GetString());
        Assert.NotNull(history[0].GetProperty("shipments")[0].GetProperty("returnCode").GetString());
        Assert.Equal("Failed", history[1].GetProperty("result").GetString());
        var close = new { version = detail.GetProperty("version").GetInt32(), stopLineIds = Array.Empty<Guid>() };
        await Post(fixture.Staff, route + "/close", close, HttpStatusCode.Forbidden);
        await Post(fixture.Manager, route + "/close", close, HttpStatusCode.NoContent);
        var closed = await fixture.Department.GetFromJsonAsync<JsonElement>(route);
        Assert.NotEqual(JsonValueKind.Null, closed.GetProperty("closedAt").ValueKind);
        var requestAudit = await fixture.Manager.GetFromJsonAsync<JsonElement>("/api/v1/history/activity/repair-requests");
        Assert.Contains(requestAudit.GetProperty("items").EnumerateArray(), item => item.GetProperty("actionCode").GetString() == "REPAIR_REQUEST_CLOSED");
        var taskAudit = await fixture.Manager.GetFromJsonAsync<JsonElement>("/api/v1/history/activity/repair-tasks?actionCode=REPAIR_TASK_ASSIGNED");
        Assert.Equal(2, taskAudit.GetProperty("totalCount").GetInt32());
        var assignmentEvent = taskAudit.GetProperty("items")[0].GetProperty("id").GetGuid();
        var auditDetail = await fixture.Manager.GetFromJsonAsync<JsonElement>($"/api/v1/history/activity/repair-tasks/{assignmentEvent}");
        Assert.Equal(code, JsonDocument.Parse(auditDetail.GetProperty("afterData").GetString()!).RootElement.GetProperty("requestCode").GetString());
        await fixture.InDb(async db => Assert.Empty(await db.Set<ProcurementRequest>().ToListAsync()));
    }

    [PostgreSqlFact]
    public async Task Missing_device_is_hidden_and_rejects_the_entire_repair_request_until_recovered()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        const string code = "TB-ROLE-001";
        var options = Requests + "/devices?search=" + code;
        Assert.Single((await fixture.Manager.GetFromJsonAsync<JsonElement>(options)).EnumerateArray());
        async Task SetCondition(DeviceCondition condition) => await fixture.InDb(async db =>
        {
            (await db.Devices.SingleAsync(x => x.DeviceCode == code)).Condition = condition;
            await db.SaveChangesAsync();
        });

        await SetCondition(DeviceCondition.Missing);
        Assert.Empty((await fixture.Manager.GetFromJsonAsync<JsonElement>(options)).EnumerateArray());
        var available = await fixture.Manager.GetFromJsonAsync<JsonElement>(Requests + "/devices");
        Assert.Equal("TB-ROLE-002", Assert.Single(available.EnumerateArray()).GetProperty("code").GetString());

        var request = new
        {
            requestId = Guid.NewGuid(), title = "Check equipment",
            lines = new[] { "TB-ROLE-002", code }.Select(deviceCode => new { deviceCode, description = "Check power" })
        };
        using var response = await fixture.Manager.PostAsJsonAsync(Requests, request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("REPAIR_DEVICE_MISSING", error.GetProperty("code").GetString());
        Assert.Contains(code, error.GetProperty("detail").GetString());
        Assert.Empty((await fixture.Manager.GetFromJsonAsync<JsonElement>(Requests)).EnumerateArray());

        await SetCondition(DeviceCondition.Damaged);
        Assert.Single((await fixture.Manager.GetFromJsonAsync<JsonElement>(options)).EnumerateArray());
        var created = await Post(fixture.Manager, Requests, request, HttpStatusCode.Created);
        await SetCondition(DeviceCondition.Missing);
        var replay = await Post(fixture.Manager, Requests, request, HttpStatusCode.Created);
        Assert.Equal(created.GetProperty("code").GetString(), replay.GetProperty("code").GetString());
        await Post(fixture.Manager, Requests, request with { requestId = Guid.NewGuid() }, HttpStatusCode.Conflict);
    }

    [PostgreSqlFact]
    public async Task Manager_creates_task_without_verification_and_staff_completes_when_no_fault_is_found()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        const string deviceCode = "TB-ROLE-003";
        var created = await Post(fixture.Department, Requests, new
        {
            requestId = Guid.NewGuid(), title = "Check equipment",
            lines = new[] { new { deviceCode, description = "Check intermittent noise." } }
        }, HttpStatusCode.Created);
        var route = Requests + "/" + created.GetProperty("code").GetString();
        var detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        var line = detail.GetProperty("lines")[0];
        Assert.True(line.GetProperty("canAssign").GetBoolean());
        Assert.Equal(JsonValueKind.Null, line.GetProperty("task").ValueKind);
        await Post(fixture.Manager, route + "/assignments", new
        {
            version = detail.GetProperty("version").GetInt32(),
            lineIds = new[] { line.GetProperty("id").GetGuid() }, assigneeCode = "TK_STAFF"
        }, HttpStatusCode.NoContent);
        detail = await fixture.Staff.GetFromJsonAsync<JsonElement>(route);
        var taskId = detail.GetProperty("lines")[0].GetProperty("task").GetProperty("id").GetGuid();
        var sessionRoute = "/api/v1/damage-sessions/" + taskId;
        foreach (var viewer in new[] { fixture.Manager, fixture.Staff, fixture.Department })
        {
            var session = await viewer.GetFromJsonAsync<JsonElement>(sessionRoute);
            var assignment = session.GetProperty("assignment");
            Assert.Equal("TK_STAFF", assignment.GetProperty("assigneeCode").GetString());
            Assert.Equal("Test Staff", assignment.GetProperty("assigneeName").GetString());
            Assert.Equal(created.GetProperty("code").GetString(), assignment.GetProperty("requestCode").GetString());
            Assert.False(assignment.GetProperty("requestClosed").GetBoolean());
        }
        using (var unrelated = await fixture.Receiver.GetAsync(sessionRoute))
            Assert.Equal(HttpStatusCode.NotFound, unrelated.StatusCode);
        var tasks = Requests + "/tasks";
        var assigned = await fixture.Manager.GetFromJsonAsync<JsonElement>(tasks + "?search=role-003&status=Assigned&pageSize=1");
        Assert.Equal(1, assigned.GetProperty("totalCount").GetInt32());
        var taskRow = Assert.Single(assigned.GetProperty("items").EnumerateArray());
        Assert.Equal(taskId, taskRow.GetProperty("id").GetGuid());
        Assert.Equal(deviceCode, taskRow.GetProperty("deviceCode").GetString());
        Assert.Equal("TK_STAFF", taskRow.GetProperty("assigneeCode").GetString());
        Assert.Equal("Assigned", taskRow.GetProperty("status").GetString());
        Assert.False(taskRow.GetProperty("canCreateRepair").GetBoolean());
        Assert.Equal("AssigneeRequired", taskRow.GetProperty("creationBlock").GetString());
        var openTasks = await fixture.Staff.GetFromJsonAsync<JsonElement>(tasks + "?openOnly=true");
        var selectableTask = Assert.Single(openTasks.GetProperty("items").EnumerateArray());
        Assert.True(selectableTask.GetProperty("canCreateRepair").GetBoolean());
        Assert.Equal(JsonValueKind.Null, selectableTask.GetProperty("creationBlock").ValueKind);
        await fixture.InDb(async db =>
        {
            var device = await db.Devices.SingleAsync(x => x.DeviceCode == deviceCode);
            db.DeviceOperationHolds.Add(new DeviceOperationHold
            {
                DeviceCode = deviceCode, DeviceId = device.Id, OperationId = Guid.NewGuid(),
                OperationKind = DeviceOperationKind.Loan, HeldAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        });
        var heldTasks = await fixture.Staff.GetFromJsonAsync<JsonElement>(tasks + "?openOnly=true");
        var heldTask = Assert.Single(heldTasks.GetProperty("items").EnumerateArray());
        Assert.False(heldTask.GetProperty("canCreateRepair").GetBoolean());
        Assert.Equal("DeviceInLoan", heldTask.GetProperty("creationBlock").GetString());
        var blocked = (await fixture.Staff.GetFromJsonAsync<JsonElement>(route)).GetProperty("lines")[0].GetProperty("task");
        Assert.False(blocked.GetProperty("canStart").GetBoolean());
        Assert.Equal("DeviceInLoan", blocked.GetProperty("creationBlock").GetString());
        await Post(fixture.Staff, route + "/tasks/" + taskId + "/attempts",
            new { requestId = Guid.NewGuid(), method = "OnSite" }, HttpStatusCode.Conflict);
        await fixture.InDb(async db =>
        {
            db.DeviceOperationHolds.Remove(await db.DeviceOperationHolds.SingleAsync(x => x.DeviceCode == deviceCode));
            await db.SaveChangesAsync();
        });
        var released = (await fixture.Staff.GetFromJsonAsync<JsonElement>(route)).GetProperty("lines")[0].GetProperty("task");
        Assert.True(released.GetProperty("canStart").GetBoolean());
        Assert.Equal(JsonValueKind.Null, released.GetProperty("creationBlock").ValueKind);
        Assert.Equal(1, (await fixture.Staff.GetFromJsonAsync<JsonElement>(tasks)).GetProperty("totalCount").GetInt32());
        Assert.Equal(1, (await fixture.Department.GetFromJsonAsync<JsonElement>(tasks)).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await fixture.Receiver.GetFromJsonAsync<JsonElement>(tasks)).GetProperty("totalCount").GetInt32());
        await fixture.InDb(async db =>
        {
            Assert.Equal(DeviceCondition.Good, (await db.Devices.SingleAsync(x => x.DeviceCode == deviceCode)).Condition);
            Assert.Equal(taskId, (await db.Set<DeviceDamageSession>().SingleAsync()).Id);
            Assert.Empty(await db.Set<DamageReportDecision>().ToListAsync());
        });

        var attempt = await Post(fixture.Staff, route + "/tasks/" + taskId + "/attempts",
            new { requestId = Guid.NewGuid(), method = "OnSite" });
        var orderRoute = Orders + "/" + attempt.GetProperty("orderCode").GetString();
        var order = await fixture.Staff.GetFromJsonAsync<JsonElement>(orderRoute);
        Assert.Equal(taskId, order.GetProperty("items")[0].GetProperty("damageSessionId").GetGuid());
        await Post(fixture.Staff, orderRoute + "/results", new
        {
            requestId = Guid.NewGuid(), version = order.GetProperty("version").GetInt32(),
            items = new[] { new { itemNo = 1, result = "Completed", description = "No fault found." } }
        }, HttpStatusCode.NoContent);
        detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        var completedLine = detail.GetProperty("lines")[0];
        Assert.True(completedLine.GetProperty("task").GetProperty("sessionClosed").GetBoolean());
        Assert.True(completedLine.GetProperty("hasResult").GetBoolean());
        Assert.Equal("No fault found.", completedLine.GetProperty("attempts")[0].GetProperty("description").GetString());
        Assert.Equal(0, (await fixture.Manager.GetFromJsonAsync<JsonElement>(tasks + "?status=Assigned")).GetProperty("totalCount").GetInt32());
        Assert.Equal(1, (await fixture.Manager.GetFromJsonAsync<JsonElement>(tasks + "?status=Completed")).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await fixture.Manager.GetFromJsonAsync<JsonElement>(tasks + "?openOnly=true")).GetProperty("totalCount").GetInt32());
        var ready = await fixture.Manager.GetFromJsonAsync<JsonElement>(Requests + "/search?status=ReadyToClose&sortBy=Results");
        Assert.Equal(1, Assert.Single(ready.GetProperty("items").EnumerateArray()).GetProperty("resultCount").GetInt32());
        await Post(fixture.Manager, route + "/close",
            new { version = detail.GetProperty("version").GetInt32(), stopLineIds = Array.Empty<Guid>() }, HttpStatusCode.NoContent);
        await fixture.InDb(async db =>
            Assert.Equal(DeviceCondition.Good, (await db.Devices.SingleAsync(x => x.DeviceCode == deviceCode)).Condition));
    }

    [PostgreSqlFact]
    public async Task Request_search_combines_filters_and_sorts_before_paging_without_bypassing_scope()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        async Task<string> Create(HttpClient client, string title, params string[] devices)
        {
            var response = await Post(client, Requests, new
            {
                requestId = Guid.NewGuid(), title,
                lines = devices.Select(deviceCode => new { deviceCode, description = "Inspect the device." }).ToArray()
            }, HttpStatusCode.Created);
            return response.GetProperty("code").GetString()!;
        }
        var alpha = await Create(fixture.Manager, "Alpha equipment", "TB-ROLE-001", "TB-ROLE-002");
        var beta = await Create(fixture.Manager, "Beta equipment", "TB-ROLE-002");
        var gamma = await Create(fixture.Department, "Gamma equipment", "TB-ROLE-003");
        var detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(Requests + "/" + alpha);
        var selected = detail.GetProperty("lines")[0].GetProperty("id").GetGuid();
        await Post(fixture.Manager, Requests + "/" + alpha + "/assignments", new
        {
            version = detail.GetProperty("version").GetInt32(), lineIds = new[] { selected }, assigneeCode = "TK_STAFF"
        }, HttpStatusCode.NoContent);

        var search = Requests + "/search";
        var filtered = await fixture.Manager.GetFromJsonAsync<JsonElement>(search +
            "?search=role-001&departmentCode=pb_test&assignee=test%20staff&status=Assigned&assignment=Partial" +
            "&createdFrom=2026-10-21T00%3A00%3A00%2B07%3A00&createdTo=2026-10-21T23%3A59%3A59%2B07%3A00");
        var row = Assert.Single(filtered.GetProperty("items").EnumerateArray());
        Assert.Equal(alpha, row.GetProperty("code").GetString());
        Assert.Equal(2, row.GetProperty("deviceCount").GetInt32());
        Assert.Equal(1, row.GetProperty("assignedCount").GetInt32());
        Assert.Equal(0, row.GetProperty("resultCount").GetInt32());

        var page = await fixture.Manager.GetFromJsonAsync<JsonElement>(search + "?search=equipment&sortBy=Title&descending=false&page=2&pageSize=1");
        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(beta, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("code").GetString());
        var reverse = await fixture.Manager.GetFromJsonAsync<JsonElement>(search + "?sortBy=Title&pageSize=1");
        Assert.Equal(gamma, Assert.Single(reverse.GetProperty("items").EnumerateArray()).GetProperty("code").GetString());

        var department = await fixture.Department.GetFromJsonAsync<JsonElement>(search + "?departmentCode=PB_TEST");
        Assert.Equal(0, department.GetProperty("totalCount").GetInt32());
        var staff = await fixture.Staff.GetFromJsonAsync<JsonElement>(search + "?search=TB-ROLE-002");
        Assert.Equal(0, staff.GetProperty("totalCount").GetInt32());

        using var invalidDate = await fixture.Manager.GetAsync(search + "?createdFrom=2026-10-22T00%3A00%3A00Z&createdTo=2026-10-21T00%3A00%3A00Z");
        Assert.Equal(HttpStatusCode.BadRequest, invalidDate.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Closing_unfinished_work_requires_a_reason_and_explicit_line_selection()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var created = await Post(fixture.Department, Requests, new
        {
            requestId = Guid.NewGuid(), title = "Return to service",
            lines = new[] { new { deviceCode = "TB-ROLE-003", description = "Test equipment." } }
        }, HttpStatusCode.Created);
        var route = Requests + "/" + created.GetProperty("code").GetString();
        var detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        var line = detail.GetProperty("lines")[0].GetProperty("id").GetGuid();
        var version = detail.GetProperty("version").GetInt32();
        await Post(fixture.Manager, route + "/close", new { version, stopLineIds = Array.Empty<Guid>(), reason = "Withdrawn" }, HttpStatusCode.Conflict);
        await Post(fixture.Manager, route + "/close", new { version, stopLineIds = new[] { line } }, HttpStatusCode.BadRequest);
        await Post(fixture.Manager, route + "/close", new { version, stopLineIds = new[] { line }, reason = "Withdrawn" }, HttpStatusCode.NoContent);
        var closed = await fixture.Department.GetFromJsonAsync<JsonElement>(route);
        Assert.True(closed.GetProperty("lines")[0].GetProperty("stopped").GetBoolean());
    }

    [PostgreSqlTheory]
    [InlineData("Failed")]
    [InlineData("NotExecuted")]
    [InlineData("Stopped")]
    public async Task New_request_after_unsuccessful_repair_keeps_the_previous_task_and_starts_fresh(string outcome)
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        const string deviceCode = "TB-ROLE-003";
        await fixture.InDb(async db =>
        {
            var teammate = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_FOREIGN");
            var department = (await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001")).DepartmentId;
            (await db.UserProfiles.SingleAsync(x => x.Id == teammate.UserProfileId)).DepartmentId = department;
            await db.SaveChangesAsync();
        });
        var report = await Post(fixture.Manager, "/api/v1/damage-reports", new
        {
            requestId = Guid.NewGuid(), deviceCode, incidentType = "DAMAGE", incidentDescription = "Power failure"
        }, HttpStatusCode.Created);
        var verified = await Post(fixture.Manager, "/api/v1/damage-reports/" + report.GetProperty("reportCode").GetString() + "/verify",
            new { requestId = Guid.NewGuid(), expectedVersion = 1, outcome = "ConfirmedDamaged", reason = "Verified" });

        async Task<JsonElement> CreateAndAssign(string assigneeCode)
        {
            var created = await Post(fixture.Department, Requests, new
            {
                requestId = Guid.NewGuid(), title = "Repair device", lines = new[] { new { deviceCode, description = "No power" } }
            }, HttpStatusCode.Created);
            var route = Requests + "/" + created.GetProperty("code").GetString();
            var detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
            await Post(fixture.Manager, route + "/assignments", new
            {
                version = detail.GetProperty("version").GetInt32(), assigneeCode,
                lineIds = new[] { detail.GetProperty("lines")[0].GetProperty("id").GetGuid() }
            }, HttpStatusCode.NoContent);
            return await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        }

        var first = await CreateAndAssign("TK_STAFF");
        var firstRoute = Requests + "/" + first.GetProperty("code").GetString();
        var line = first.GetProperty("lines")[0];
        var oldId = line.GetProperty("task").GetProperty("id").GetGuid();
        Assert.Equal(verified.GetProperty("damageSessionId").GetGuid(), oldId);
        if (outcome != "Stopped")
        {
            var attempt = await Post(fixture.Staff, firstRoute + "/tasks/" + oldId + "/attempts",
                new { requestId = Guid.NewGuid(), method = "OnSite" });
            var orderRoute = Orders + "/" + attempt.GetProperty("orderCode").GetString();
            var order = await fixture.Staff.GetFromJsonAsync<JsonElement>(orderRoute);
            await Post(fixture.Staff, orderRoute + "/results", Result(order, outcome), HttpStatusCode.NoContent);
        }
        var current = await fixture.Manager.GetFromJsonAsync<JsonElement>(firstRoute);
        await Post(fixture.Manager, firstRoute + "/close", new
        {
            version = current.GetProperty("version").GetInt32(), reason = "End this request",
            stopLineIds = outcome == "Stopped" ? new[] { line.GetProperty("id").GetGuid() } : Array.Empty<Guid>()
        }, HttpStatusCode.NoContent);

        var second = await CreateAndAssign("TK_FOREIGN");
        var newId = second.GetProperty("lines")[0].GetProperty("task").GetProperty("id").GetGuid();
        Assert.NotEqual(oldId, newId);
        var oldLine = (await fixture.Staff.GetFromJsonAsync<JsonElement>(firstRoute)).GetProperty("lines")[0];
        Assert.Equal(oldId, oldLine.GetProperty("task").GetProperty("id").GetGuid());
        Assert.Equal("TK_STAFF", oldLine.GetProperty("task").GetProperty("assigneeCode").GetString());
        var oldTasks = await fixture.Staff.GetFromJsonAsync<JsonElement>(Requests + "/tasks");
        var oldRow = Assert.Single(oldTasks.GetProperty("items").EnumerateArray());
        Assert.Equal(outcome, oldRow.GetProperty("status").GetString());
        Assert.Equal(outcome == "Stopped" ? 0 : 1, oldRow.GetProperty("orders").GetArrayLength());
        var newTasks = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(Requests + "/tasks?openOnly=true");
        var newRow = Assert.Single(newTasks.GetProperty("items").EnumerateArray());
        Assert.Equal(newId, newRow.GetProperty("id").GetGuid());
        Assert.Equal("Assigned", newRow.GetProperty("status").GetString());
        Assert.True(newRow.GetProperty("canCreateRepair").GetBoolean());
        Assert.Empty(newRow.GetProperty("orders").EnumerateArray());
        await fixture.InDb(async db =>
        {
            Assert.Equal(newId, (await db.Set<DeviceDamageSession>().SingleAsync(x => x.ClosedAt == null)).Id);
            Assert.Equal(DeviceCondition.Damaged, (await db.Devices.SingleAsync(x => x.DeviceCode == deviceCode)).Condition);
        });
    }

    [PostgreSqlFact]
    public async Task Draft_requires_a_common_assignee_but_can_be_handed_over_as_a_whole()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        await fixture.InDb(async db =>
        {
            var teammate = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_FOREIGN");
            var department = (await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001")).DepartmentId;
            (await db.UserProfiles.SingleAsync(x => x.Id == teammate.UserProfileId)).DepartmentId = department;
            await db.SaveChangesAsync();
        });
        var created = await Post(fixture.Manager, Requests, new
        {
            requestId = Guid.NewGuid(), title = "Repair two devices",
            lines = new[] { "TB-ROLE-001", "TB-ROLE-002" }.Select(deviceCode => new { deviceCode, description = "Check device" })
        }, HttpStatusCode.Created);
        var route = Requests + "/" + created.GetProperty("code").GetString();
        var detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        var lineIds = detail.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("id").GetGuid()).ToArray();
        await Post(fixture.Manager, route + "/assignments", new
        {
            version = detail.GetProperty("version").GetInt32(), lineIds, assigneeCode = "TK_STAFF"
        }, HttpStatusCode.NoContent);
        detail = await fixture.Staff.GetFromJsonAsync<JsonElement>(route);
        var draft = await Post(fixture.Staff, Requests + "/tasks/drafts", new
        {
            requestId = Guid.NewGuid(), orderType = "Repair",
            items = detail.GetProperty("lines").EnumerateArray().Select(line => new
            {
                deviceCode = line.GetProperty("deviceCode").GetString(), executionMethod = "OnSite",
                damageSessionId = line.GetProperty("task").GetProperty("id").GetGuid(), workDescription = "Check device"
            })
        });
        var orderRoute = Orders + "/" + draft.GetProperty("orderCode").GetString();
        var version = (await fixture.Manager.GetFromJsonAsync<JsonElement>(route)).GetProperty("version").GetInt32();
        var handover = new { version, lineIds, assigneeCodes = new[] { "TK_FOREIGN" } };
        using var rejected = await fixture.Manager.PostAsJsonAsync(route + "/assignments",
            handover with { lineIds = new[] { lineIds[0] } });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("REPAIR_DRAFT_COMMON_ASSIGNEE_REQUIRED",
            (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.True((await fixture.Staff.GetFromJsonAsync<JsonElement>(orderRoute)).GetProperty("canEditDraft").GetBoolean());

        await Post(fixture.Manager, route + "/assignments", handover, HttpStatusCode.NoContent);
        var order = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(orderRoute);
        Assert.True(order.GetProperty("canEditDraft").GetBoolean());
        await Post(fixture.ForeignStaff, orderRoute + "/submit-draft", new
        {
            requestId = Guid.NewGuid(), version = order.GetProperty("version").GetInt32()
        }, HttpStatusCode.NoContent);
    }

    [PostgreSqlFact]
    public async Task Selected_tasks_share_one_order_with_independent_device_details_and_results()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        await fixture.InDb(async db =>
        {
            var first = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001");
            var second = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-003");
            var staffDepartment = first.DepartmentId;
            first.DepartmentId = second.DepartmentId;
            var teammate = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_FOREIGN");
            (await db.UserProfiles.SingleAsync(x => x.Id == teammate.UserProfileId)).DepartmentId = staffDepartment;
            db.Suppliers.Add(new Supplier { DisplayCode = "NCC-REPAIR", Name = "Repair facility" });
            await db.SaveChangesAsync();
        });
        var created = await Post(fixture.Department, Requests, new
        {
            requestId = Guid.NewGuid(), title = "Repair two devices",
            lines = new[] { "TB-ROLE-001", "TB-ROLE-003" }.Select(deviceCode => new { deviceCode, description = "Initial report" })
        }, HttpStatusCode.Created);
        var route = Requests + "/" + created.GetProperty("code").GetString();
        var detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        await Post(fixture.Manager, route + "/assignments", new
        {
            version = detail.GetProperty("version").GetInt32(), assigneeCode = "TK_STAFF",
            lineIds = new[] { detail.GetProperty("lines")[0].GetProperty("id").GetGuid() }
        }, HttpStatusCode.NoContent);
        var outstandingRoute = Requests + "/search?assignment=NeedsAssignment";
        var outstanding = await fixture.Manager.GetFromJsonAsync<JsonElement>(outstandingRoute);
        Assert.Equal(1, Assert.Single(outstanding.GetProperty("items").EnumerateArray()).GetProperty("unassignedCount").GetInt32());
        detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        await Post(fixture.Manager, route + "/assignments", new
        {
            version = detail.GetProperty("version").GetInt32(), assigneeCode = "TK_STAFF",
            lineIds = new[] { detail.GetProperty("lines")[1].GetProperty("id").GetGuid() }
        }, HttpStatusCode.NoContent);
        outstanding = await fixture.Manager.GetFromJsonAsync<JsonElement>(outstandingRoute);
        Assert.Empty(outstanding.GetProperty("items").EnumerateArray());
        detail = await fixture.Staff.GetFromJsonAsync<JsonElement>(route);
        var items = detail.GetProperty("lines").EnumerateArray().Select((line, index) => new
        {
            deviceCode = line.GetProperty("deviceCode").GetString(),
            damageSessionId = line.GetProperty("task").GetProperty("id").GetGuid(),
            executionMethod = index == 0 ? "OnSite" : "External",
            workDescription = "Edited work " + index,
            notes = "Device note " + index
        }).ToArray();
        var input = new { requestId = Guid.NewGuid(), orderType = "Repair", notes = "Shared order note", items };
        var endpoint = Requests + "/tasks/drafts";
        await Post(fixture.Manager, endpoint, input, HttpStatusCode.Forbidden);
        var code = (await Post(fixture.Staff, endpoint, input)).GetProperty("orderCode").GetString();
        Assert.Equal(code, (await Post(fixture.Staff, endpoint, input)).GetProperty("orderCode").GetString());
        await Post(fixture.Staff, endpoint, input with { notes = "Different payload" }, HttpStatusCode.Conflict);

        var orderRoute = Orders + "/" + code;
        var order = await fixture.Staff.GetFromJsonAsync<JsonElement>(orderRoute);
        Assert.Equal("Shared order note", order.GetProperty("notes").GetString());
        Assert.Equal(2, order.GetProperty("items").GetArrayLength());
        Assert.Equal("Edited work 0", order.GetProperty("items")[0].GetProperty("workDescription").GetString());
        Assert.Equal("External", order.GetProperty("items")[1].GetProperty("executionMethod").GetString());
        Assert.Equal("Device note 1", order.GetProperty("items")[1].GetProperty("notes").GetString());

        Assert.Equal("Created", order.GetProperty("status").GetString());
        Assert.True(order.GetProperty("canEditDraft").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.ForeignStaff.GetAsync(orderRoute)).StatusCode);
        await fixture.InDb(async db => Assert.False(await db.DeviceOperationHolds.AnyAsync()));

        var editedItems = items.Select((item, index) => index == 0 ? item with { workDescription = "Updated draft work" } : item).ToArray();
        using var edit = await fixture.Staff.PutAsJsonAsync(orderRoute + "/draft", new
        {
            requestId = Guid.NewGuid(), version = order.GetProperty("version").GetInt32(),
            notes = "Revised shared note", items = editedItems
        });
        Assert.True(edit.IsSuccessStatusCode, await edit.Content.ReadAsStringAsync());
        order = await fixture.Staff.GetFromJsonAsync<JsonElement>(orderRoute);
        Assert.Equal("Updated draft work", order.GetProperty("items")[0].GetProperty("workDescription").GetString());

        var tasks = await fixture.Staff.GetFromJsonAsync<JsonElement>(Requests + "/tasks");
        Assert.All(tasks.GetProperty("items").EnumerateArray(), task =>
            Assert.Equal(code, Assert.Single(task.GetProperty("orders").EnumerateArray()).GetProperty("code").GetString()));

        detail = await fixture.Manager.GetFromJsonAsync<JsonElement>(route);
        await Post(fixture.Manager, route + "/assignments", new
        {
            version = detail.GetProperty("version").GetInt32(),
            lineIds = new[] { detail.GetProperty("lines")[0].GetProperty("id").GetGuid() },
            assigneeCodes = new[] { "TK_STAFF", "TK_FOREIGN" }
        }, HttpStatusCode.NoContent);
        var sharedOrder = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(orderRoute);
        Assert.True(sharedOrder.GetProperty("items")[0].GetProperty("canExecute").GetBoolean());
        Assert.Single(sharedOrder.GetProperty("items").EnumerateArray());
        Assert.False(sharedOrder.GetProperty("canEditDraft").GetBoolean());
        Assert.True(!sharedOrder.TryGetProperty("notes", out var hiddenNotes) || hiddenNotes.ValueKind == JsonValueKind.Null);

        var transition = new { requestId = Guid.NewGuid(), version = order.GetProperty("version").GetInt32() };
        await fixture.InDb(async db =>
        {
            (await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001")).Status = EntityStatus.Locked;
            await db.SaveChangesAsync();
        });
        await Post(fixture.Staff, orderRoute + "/submit-draft", transition, HttpStatusCode.Conflict);
        await fixture.InDb(async db =>
        {
            (await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001")).Status = EntityStatus.Active;
            await db.SaveChangesAsync();
        });
        await Post(fixture.Staff, orderRoute + "/submit-draft", transition, HttpStatusCode.NoContent);
        order = await fixture.Staff.GetFromJsonAsync<JsonElement>(orderRoute);
        var scopedOrders = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(Orders);
        Assert.Single(Assert.Single(scopedOrders.GetProperty("items").EnumerateArray()).GetProperty("items").EnumerateArray());
        scopedOrders = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(Orders + "?deviceCode=TB-ROLE-003");
        Assert.Empty(scopedOrders.GetProperty("items").EnumerateArray());
        Assert.Equal(2, (await fixture.Manager.GetFromJsonAsync<JsonElement>(orderRoute)).GetProperty("items").GetArrayLength());
        var slip = await Post(fixture.Staff, Exports, new
        {
            requestId = Guid.NewGuid(), serviceOrderCode = code, facilityCode = "NCC-REPAIR", itemNos = new[] { 2 }
        }, HttpStatusCode.Created);
        var slipCode = slip.GetProperty("displayCode").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.ForeignStaff.GetAsync(Exports + "/" + slipCode)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.ForeignStaff.GetAsync(Exports + "/" + slipCode + "/history")).StatusCode);
        var scopedExports = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(Exports + "?serviceOrderCode=" + code);
        Assert.Empty(scopedExports.GetProperty("items").EnumerateArray());

        const string returnEndpoint = "/api/v1/export-return-slips";
        var returned = await Post(fixture.Staff, returnEndpoint, new
        {
            requestId = Guid.NewGuid(), exportSlipCode = slipCode, handoverPersonName = "Technician", receivedByAccountCode = "TK_STAFF",
            receivedAt = new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero),
            items = new[] { new { itemNo = 2, conditionAtReturn = "Good" } }
        }, HttpStatusCode.Created);
        var returnRoute = returnEndpoint + "/" + returned.GetProperty("displayCode").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.ForeignStaff.GetAsync(returnRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.ForeignStaff.GetAsync(returnRoute + "/history")).StatusCode);
        var scopedReturns = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(returnEndpoint + "?exportSlipCode=" + slipCode);
        Assert.Empty(scopedReturns.GetProperty("items").EnumerateArray());

        order = await fixture.Staff.GetFromJsonAsync<JsonElement>(orderRoute);
        var forbidden = new
        {
            requestId = Guid.NewGuid(), version = order.GetProperty("version").GetInt32(),
            items = new[] { new { itemNo = 2, result = "NotExecuted", description = "Unauthorized." } }
        };
        await Post(fixture.ForeignStaff, orderRoute + "/results", forbidden, HttpStatusCode.Forbidden);
        await Post(fixture.ForeignStaff, orderRoute + "/results", Result(order, "Completed"), HttpStatusCode.NoContent);
        detail = await fixture.Department.GetFromJsonAsync<JsonElement>(route);
        var detailLines = detail.GetProperty("lines");
        Assert.True(detailLines[0].GetProperty("hasResult").GetBoolean());
        Assert.False(detailLines[1].GetProperty("hasResult").GetBoolean());
        Assert.Equal("External", detailLines[1].GetProperty("attempts")[0].GetProperty("method").GetString());
        var tasksRoute = Requests + "/tasks";
        var combined = tasksRoute + "?search=Repair%20two%20devices&departmentCode=" + detail.GetProperty("departmentCode").GetString()
            + "&assignee=TK_STAFF&assigned=true&hasOrder=true&orderCode=" + code
            + "&taskFrom=2026-10-21T00:00:00Z&taskTo=2026-10-22T00:00:00Z&sortBy=Device&descending=false&pageSize=1";
        var firstPage = await fixture.Manager.GetFromJsonAsync<JsonElement>(combined);
        var secondPage = await fixture.Manager.GetFromJsonAsync<JsonElement>(combined + "&page=2");
        Assert.Equal(2, firstPage.GetProperty("totalCount").GetInt32());
        var firstTask = Assert.Single(firstPage.GetProperty("items").EnumerateArray());
        var nextTask = Assert.Single(secondPage.GetProperty("items").EnumerateArray());
        Assert.NotEqual(firstTask.GetProperty("id").GetGuid(), nextTask.GetProperty("id").GetGuid());

        var externalTasks = await fixture.Manager.GetFromJsonAsync<JsonElement>(combined + "&method=External");
        Assert.Equal("TB-ROLE-003", Assert.Single(externalTasks.GetProperty("items").EnumerateArray()).GetProperty("deviceCode").GetString());
        externalTasks = await fixture.ForeignStaff.GetFromJsonAsync<JsonElement>(combined + "&method=External");
        Assert.Empty(externalTasks.GetProperty("items").EnumerateArray());
        externalTasks = await fixture.Manager.GetFromJsonAsync<JsonElement>(combined + "&method=External&result=Completed");
        Assert.Empty(externalTasks.GetProperty("items").EnumerateArray());
        var completedTasks = await fixture.Manager.GetFromJsonAsync<JsonElement>(combined + "&method=OnSite&result=Completed");
        Assert.Equal("TB-ROLE-001", Assert.Single(completedTasks.GetProperty("items").EnumerateArray()).GetProperty("deviceCode").GetString());
        using var invalidRange = await fixture.Manager.GetAsync(tasksRoute + "?taskFrom=2026-10-22T00:00:00Z&taskTo=2026-10-21T00:00:00Z");
        Assert.Equal(HttpStatusCode.BadRequest, invalidRange.StatusCode);
        var search = await fixture.Manager.GetFromJsonAsync<JsonElement>(Requests + "/search");
        Assert.Equal(1, Assert.Single(search.GetProperty("items").EnumerateArray()).GetProperty("resultCount").GetInt32());
    }

    private static object Result(JsonElement order, string result) => new
    {
        requestId = Guid.NewGuid(), version = order.GetProperty("version").GetInt32(),
        items = new[] { new { itemNo = 1, result, description = "Confirmed result." } }
    };

    private static async Task<JsonElement> Post(HttpClient client, string route, object request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await client.PostAsJsonAsync(route, request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{route}: expected {expected}, received {response.StatusCode}. {body}");
        return expected is HttpStatusCode.OK or HttpStatusCode.Created ? JsonSerializer.Deserialize<JsonElement>(body) : default;
    }
}

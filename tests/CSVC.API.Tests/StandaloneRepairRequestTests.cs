using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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

        var externalCode = (await Post(fixture.Staff, startRoute, new { requestId = Guid.NewGuid(), method = "External" })).GetProperty("orderCode").GetString();
        var externalRoute = Orders + "/" + externalCode;
        var slip = await Post(fixture.Staff, Exports, new
        {
            requestId = Guid.NewGuid(), serviceOrderCode = externalCode, facilityCode = "NCC-REPAIR", itemNos = new[] { 1 }
        }, HttpStatusCode.Created);
        var slipCode = slip.GetProperty("displayCode").GetString();
        Assert.Equal("Success", slip.GetProperty("items")[0].GetProperty("result").GetString());
        var externalOrder = await fixture.Staff.GetFromJsonAsync<JsonElement>(externalRoute);
        await Post(fixture.Staff, externalRoute + "/results", Result(externalOrder, "Completed"), HttpStatusCode.Conflict);
        await Post(fixture.Staff, "/api/v1/export-return-slips", new
        {
            requestId = Guid.NewGuid(), exportSlipCode = slipCode, handoverPersonName = "Technician", receivedByAccountCode = "TK_STAFF",
            receivedAt = new DateTimeOffset(2026, 10, 21, 12, 0, 0, TimeSpan.Zero),
            items = new[] { new { itemNo = 1, conditionAtReturn = "Good" } }
        }, HttpStatusCode.Created);
        externalOrder = await fixture.Staff.GetFromJsonAsync<JsonElement>(externalRoute);
        await Post(fixture.Staff, externalRoute + "/results", Result(externalOrder, "Completed"), HttpStatusCode.NoContent);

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
        await fixture.InDb(async db => Assert.Empty(await db.Set<ProcurementRequest>().ToListAsync()));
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
        await Post(fixture.Manager, route + "/close",
            new { version = detail.GetProperty("version").GetInt32(), stopLineIds = Array.Empty<Guid>() }, HttpStatusCode.NoContent);
        await fixture.InDb(async db =>
            Assert.Equal(DeviceCondition.Good, (await db.Devices.SingleAsync(x => x.DeviceCode == deviceCode)).Condition));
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

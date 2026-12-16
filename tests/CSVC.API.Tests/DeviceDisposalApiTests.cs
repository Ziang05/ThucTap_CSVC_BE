using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.Devices;
using CSVC.Core.DamageReports;
using CSVC.Core.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace CSVC.API.Tests;

public sealed class DeviceDisposalApiTests
{
    private const string Root = "/api/v1/device-disposals";

    [PostgreSqlFact]
    public async Task Draft_commands_preserve_order_audit_scope_and_idempotency()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var requestId = Guid.NewGuid();
        var body = new { requestId, deviceCodes = Array.Empty<string>() };
        using var created = await fixture.Staff.PostAsJsonAsync(Root, body);
        var draft = await Read(created, HttpStatusCode.Created);
        var route = Root + "/" + draft.GetProperty("disposalCode").GetString();
        Assert.EndsWith(route, created.Headers.Location?.ToString());
        Assert.True(created.Headers.CacheControl?.NoStore);
        Assert.Equal(1, draft.GetProperty("version").GetInt32());
        Assert.Equal("Draft", draft.GetProperty("status").GetString());

        await Expect(await fixture.Manager.PostAsJsonAsync(Root, body), HttpStatusCode.Forbidden, "DISPOSAL_FORBIDDEN");
        await Expect(await fixture.Department.GetAsync(route), HttpStatusCode.Forbidden, "DISPOSAL_FORBIDDEN");
        await Expect(await fixture.ForeignStaff.GetAsync(route), HttpStatusCode.Forbidden, "DISPOSAL_FORBIDDEN");
        await Expect(await fixture.Staff.GetAsync(Root + "/TL-UNKNOWN"), HttpStatusCode.NotFound, "DISPOSAL_NOT_FOUND");
        var options = await Read(await fixture.Staff.GetAsync(Root + "/options/devices?pageSize=1"));
        Assert.Equal(2, options.GetProperty("totalCount").GetInt32());
        Assert.Single(options.GetProperty("items").EnumerateArray());

        await Expect(await fixture.Staff.PutAsJsonAsync(route + "/draft",
            new { requestId = Guid.NewGuid(), version = 1, deviceCodes = new[] { "TB-ROLE-001", "tb-role-001" } }),
            HttpStatusCode.BadRequest, "INVALID_REQUEST");
        await Expect(await fixture.Staff.PutAsJsonAsync(route + "/draft",
            new { requestId = Guid.NewGuid(), version = 1, deviceCodes = new[] { "TB-UNKNOWN" } }),
            HttpStatusCode.NotFound, "DEVICE_NOT_FOUND");
        await Expect(await fixture.Staff.PutAsJsonAsync(route + "/draft",
            new { requestId = Guid.NewGuid(), version = 1, reason = "Thiết bị xuống cấp", deviceCodes = new[] { "TB-ROLE-001", "TB-ROLE-002" } }),
            HttpStatusCode.NoContent);
        var reorder = new { requestId = Guid.NewGuid(), version = 2, reason = "Thiết bị xuống cấp", deviceCodes = new[] { "TB-ROLE-002", "TB-ROLE-001" } };
        await Expect(await fixture.Staff.PutAsJsonAsync(route + "/draft", reorder), HttpStatusCode.NoContent);
        await Expect(await fixture.Staff.PutAsJsonAsync(route + "/draft", reorder), HttpStatusCode.NoContent);
        await Expect(await fixture.Staff.PutAsJsonAsync(route + "/draft", reorder with { requestId = Guid.NewGuid() }),
            HttpStatusCode.Conflict, "VERSION_CONFLICT");

        var updated = await Read(await fixture.Staff.GetAsync(route));
        Assert.Equal(reorder.deviceCodes, updated.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("deviceCode").GetString()));
        var list = await Read(await fixture.Manager.GetAsync(Root + "?search=tb-role-001"));
        Assert.Equal(1, list.GetProperty("totalCount").GetInt32());
        var cancel = new { requestId = Guid.NewGuid(), version = 3, reason = "Dừng lập phiếu" };
        await Expect(await fixture.Staff.PostAsJsonAsync(route + "/cancel", cancel), HttpStatusCode.NoContent);
        var replay = await Read(await fixture.Staff.PostAsJsonAsync(Root, body), HttpStatusCode.Created);
        Assert.Equal("Cancelled", replay.GetProperty("status").GetString());
        var history = await Read(await fixture.Staff.GetAsync(route + "/history"));
        Assert.Equal(new[] { 4, 3, 2, 1 }, history.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("versionAfter").GetInt32()));
        var swagger = await Read(await fixture.Staff.GetAsync("/swagger/v1/swagger.json"));
        Assert.True(swagger.GetProperty("paths").TryGetProperty(Root + "/{code}/draft", out _));
    }

    [PostgreSqlFact]
    public async Task Submission_serializes_competing_drafts_and_review_releases_only_owned_holds()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        // Put the second equipment staff member in the configured department.
        await fixture.InDb(async db =>
        {
            var other = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_FOREIGN");
            var staff = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_STAFF");
            var department = (await db.UserProfiles.SingleAsync(x => x.Id == staff.UserProfileId)).DepartmentId;
            (await db.UserProfiles.SingleAsync(x => x.Id == other.UserProfileId)).DepartmentId = department;
            await db.SaveChangesAsync();
        });
        var first = await CreateDraft("TB-ROLE-001");
        var second = await CreateDraft("TB-ROLE-001");
        var submission = new { requestId = Guid.NewGuid(), version = 1 };
        var winnerRequests = await Task.WhenAll(
            fixture.Staff.PostAsJsonAsync(first + "/submit-draft", submission),
            fixture.Staff.PostAsJsonAsync(second + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }));
        var firstWon = winnerRequests[0].StatusCode == HttpStatusCode.NoContent;
        var winner = firstWon ? first : second;
        var loser = firstWon ? second : first;
        await Expect(winnerRequests[firstWon ? 0 : 1], HttpStatusCode.NoContent);
        await Expect(winnerRequests[firstWon ? 1 : 0], HttpStatusCode.Conflict, "DEVICE_BUSY");

        var mixed = await CreateDraft("TB-ROLE-002", "TB-ROLE-001");
        await Expect(await fixture.Staff.PostAsJsonAsync(mixed + "/submit-draft",
            new { requestId = Guid.NewGuid(), version = 1 }), HttpStatusCode.Conflict, "DEVICE_BUSY");
        await fixture.InDb(async db => Assert.Equal("TB-ROLE-001", (await db.DeviceOperationHolds.SingleAsync()).DeviceCode));

        var pending = await Read(await fixture.Staff.GetAsync(winner));
        Assert.Equal("PendingApproval", pending.GetProperty("status").GetString());
        Assert.Equal(1, pending.GetProperty("submissionNo").GetInt32());
        Assert.Equal("Draft", (await Read(await fixture.Staff.GetAsync(loser))).GetProperty("status").GetString());
        await Expect(await fixture.ForeignStaff.GetAsync(winner), HttpStatusCode.NotFound, "DISPOSAL_NOT_FOUND");
        await Expect(await fixture.Staff.PostAsJsonAsync(winner + "/reject", new { requestId = Guid.NewGuid(), version = 2, reason = "Lý do" }),
            HttpStatusCode.Forbidden, "DISPOSAL_FORBIDDEN");

        const string holds = "/api/v1/devices/TB-ROLE-001/reservations";
        var ownerHold = Assert.Single((await Read(await fixture.Staff.GetAsync(holds))).EnumerateArray());
        Assert.Equal("Disposal", ownerHold.GetProperty("documentType").GetString());
        Assert.Equal("PendingApproval", ownerHold.GetProperty("state").GetString());
        Assert.EndsWith(winner.Split('/')[^1], ownerHold.GetProperty("documentPath").GetString());
        var managerHold = Assert.Single((await Read(await fixture.Manager.GetAsync(holds))).EnumerateArray());
        Assert.Equal(ownerHold.GetProperty("documentCode").GetString(), managerHold.GetProperty("documentCode").GetString());
        var hiddenHold = Assert.Single((await Read(await fixture.ForeignStaff.GetAsync(holds))).EnumerateArray());
        Assert.All(hiddenHold.EnumerateObject(), property => Assert.Equal(JsonValueKind.Null, property.Value.ValueKind));

        var setCode = await Read(await fixture.Staff.GetAsync(Root + "/options/devices?search=TB-ROLE-001"));
        Assert.Equal(0, setCode.GetProperty("totalCount").GetInt32());
        var damageOptions = await Read(await fixture.Staff.GetAsync("/api/v1/damage-reports/devices?search=TB-ROLE-001"));
        Assert.False(Assert.Single(damageOptions.GetProperty("items").EnumerateArray()).GetProperty("canReport").GetBoolean());
        await Expect(await fixture.Staff.PostAsJsonAsync("/api/v1/damage-reports", new
        {
            requestId = Guid.NewGuid(), deviceCode = "TB-ROLE-001", incidentType = "DAMAGE", incidentDescription = "Máy hỏng"
        }), HttpStatusCode.Conflict, "DEVICE_BUSY");
        Assert.Empty((await Read(await fixture.Manager.GetAsync("/api/v1/repair-requests/devices?search=TB-ROLE-001"))).EnumerateArray());
        await Expect(await fixture.Manager.PostAsJsonAsync("/api/v1/repair-requests", new
        {
            requestId = Guid.NewGuid(), title = "Yêu cầu sửa", lines = new[] { new { deviceCode = "TB-ROLE-001", description = "Kiểm tra" } }
        }), HttpStatusCode.Conflict, "DEVICE_BUSY");

        // Replace the winning hold with a competing operation. Returning may release only its own rows.
        await fixture.InDb(async db =>
        {
            var hold = await db.DeviceOperationHolds.SingleAsync(x => x.DeviceCode == "TB-ROLE-001");
            hold.OperationKind = DeviceOperationKind.Loan;
            hold.OperationId = Guid.NewGuid();
            await db.SaveChangesAsync();
        });
        var review = new { requestId = Guid.NewGuid(), version = 2, reason = "  Cần sửa hồ sơ  " };
        await Expect(await fixture.Manager.PostAsJsonAsync(winner + "/return-for-revision", review with { reason = "   " }),
            HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await Expect(await fixture.Manager.PostAsJsonAsync(winner + "/return-for-revision", review), HttpStatusCode.NoContent);
        await Expect(await fixture.Manager.PostAsJsonAsync(winner + "/return-for-revision", review), HttpStatusCode.NoContent);
        var returned = await Read(await fixture.Staff.GetAsync(winner));
        Assert.Equal("Draft", returned.GetProperty("status").GetString());
        Assert.Equal("Cần sửa hồ sơ", returned.GetProperty("latestReview").GetProperty("reason").GetString());
        Assert.Equal(1, returned.GetProperty("latestReview").GetProperty("submissionNo").GetInt32());
        await fixture.InDb(async db =>
        {
            var hold = await db.DeviceOperationHolds.SingleAsync();
            Assert.Equal(DeviceOperationKind.Loan, hold.OperationKind);
            db.Remove(hold);
            await db.SaveChangesAsync();
        });

        await Expect(await fixture.Staff.PostAsJsonAsync(winner + "/submit-draft", new { requestId = Guid.NewGuid(), version = 3 }),
            HttpStatusCode.NoContent);
        await Expect(await fixture.Manager.PostAsJsonAsync(winner + "/reject", new { requestId = Guid.NewGuid(), version = 4, reason = "Không phù hợp" }),
            HttpStatusCode.NoContent);
        var rejected = await Read(await fixture.Staff.GetAsync(winner));
        Assert.Equal("Rejected", rejected.GetProperty("status").GetString());
        Assert.Equal(2, rejected.GetProperty("submissionNo").GetInt32());
        await fixture.InDb(async db => Assert.Empty(await db.DeviceOperationHolds.ToListAsync()));

        async Task<string> CreateDraft(params string[] codes)
        {
            var result = await Read(await fixture.Staff.PostAsJsonAsync(Root,
                new { requestId = Guid.NewGuid(), reason = "Hết thời gian sử dụng", deviceCodes = codes }), HttpStatusCode.Created);
            return Root + "/" + result.GetProperty("disposalCode").GetString();
        }
    }

    [PostgreSqlFact]
    public async Task Approval_and_results_preserve_holds_until_processed_and_publish_scoped_lifecycle()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        const string changed = "TB-ROLE-002";
        const string disposed = "TB-ROLE-001";
        const string deviceRoot = "/api/v1/devices";
        string barcode = "";
        await f.InDb(async db =>
        {
            var device = await db.Devices.SingleAsync(x => x.DeviceCode == disposed);
            barcode = device.Barcode;
            device.Condition = DeviceCondition.Damaged;
            var account = await db.Accounts.SingleAsync(x => x.AccountCode == "TK_MANAGER");
            db.Add(new DeviceDamageSession { DeviceId = device.Id, OpenedAt = f.Host.Clock.GetUtcNow(), OpenedByAccountId = account.Id });
            db.Add(new Supplier { DisplayCode = "TL_SUPPLIER", Name = "Disposal test" });
            await db.SaveChangesAsync();
        });
        var draft = await Read(await f.Staff.PostAsJsonAsync(Root, new
        {
            requestId = Guid.NewGuid(), reason = "Không còn nhu cầu", deviceCodes = new[] { disposed, changed }
        }), HttpStatusCode.Created);
        var code = draft.GetProperty("disposalCode").GetString();
        var route = Root + "/" + code;
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }),
            HttpStatusCode.NoContent);

        var approval = new { requestId = Guid.NewGuid(), version = 2, decisionReference = "  QD-07  ", notes = " Duyệt đủ hai dòng " };
        await Expect(await f.Staff.PostAsJsonAsync(route + "/approve", approval), HttpStatusCode.Forbidden, "DISPOSAL_FORBIDDEN");
        await f.InDb(async db =>
        {
            (await db.Devices.SingleAsync(x => x.DeviceCode == changed)).Condition = DeviceCondition.Damaged;
            await db.SaveChangesAsync();
        });
        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", approval), HttpStatusCode.Conflict, "DISPOSAL_DEVICE_CHANGED");
        await f.InDb(async db =>
        {
            (await db.Devices.SingleAsync(x => x.DeviceCode == changed)).Condition = DeviceCondition.Good;
            await db.SaveChangesAsync();
        });

        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", approval), HttpStatusCode.NoContent);
        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", approval), HttpStatusCode.NoContent);
        var approved = await Read(await f.Staff.GetAsync(route));
        Assert.Equal("QD-07", approved.GetProperty("decisionReference").GetString());
        Assert.Equal("Approved", approved.GetProperty("status").GetString());
        Assert.Equal(3, approved.GetProperty("version").GetInt32());
        Assert.Equal(2, approved.GetProperty("pendingCount").GetInt32());
        var approvalHistory = await Read(await f.Manager.GetAsync(route + "/history"));
        Assert.Equal("Duyệt đủ hai dòng", approvalHistory.GetProperty("items")[0].GetProperty("afterData").GetProperty("notes").GetString());
        foreach (var deviceCode in new[] { disposed, changed })
        {
            var device = await Read(await f.Staff.GetAsync($"{deviceRoot}/{deviceCode}"));
            Assert.Equal(1, device.GetProperty("quantity").GetInt32());
            Assert.Equal(JsonValueKind.Null, device.GetProperty("disposedAt").ValueKind);
            Assert.Equal("AwaitingDisposal", device.GetProperty("reservations")[0].GetProperty("state").GetString());
        }

        Guid equipmentDepartmentId = default;
        await f.InDb(async db => equipmentDepartmentId = (await db.Devices.SingleAsync(x => x.DeviceCode == disposed)).DepartmentId);
        var inventoryPicker = $"/api/v1/inventory-slips/options/devices?departmentId={equipmentDepartmentId}&search={disposed}";
        Assert.Equal(1, (await Read(await f.Staff.GetAsync(inventoryPicker))).GetProperty("totalCount").GetInt32());
        var now = f.Host.Clock.GetUtcNow();
        var first = new { deviceCode = disposed, resultStatus = "Disposed", performedAt = now, evidenceReference = "BB-07" };
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", new
        {
            requestId = Guid.NewGuid(), version = 3, items = new[] { first, first with { deviceCode = changed, performedAt = now.AddMinutes(1) } }
        }), HttpStatusCode.BadRequest, "DISPOSAL_RESULT_INVALID");
        var before = await Read(await f.Staff.GetAsync(route));
        Assert.Equal(3, before.GetProperty("version").GetInt32());
        Assert.Equal(2, before.GetProperty("pendingCount").GetInt32());

        await f.InDb(async db =>
        {
            var hold = await db.DeviceOperationHolds.SingleAsync(x => x.DeviceCode == changed);
            hold.OperationKind = DeviceOperationKind.Loan;
            hold.OperationId = Guid.NewGuid();
            await db.SaveChangesAsync();
        });
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", new
        {
            requestId = Guid.NewGuid(), version = 3, items = new[] { first, first with { deviceCode = changed } }
        }), HttpStatusCode.Conflict, "DISPOSAL_HOLD_LOST");
        Assert.Equal(1, (await Read(await f.Staff.GetAsync($"{deviceRoot}/{disposed}"))).GetProperty("quantity").GetInt32());

        var results = new { requestId = Guid.NewGuid(), version = 3, items = new[] { first } };
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", results), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", results), HttpStatusCode.NoContent);
        var partial = await Read(await f.Staff.GetAsync(route));
        Assert.Equal("PartiallyProcessed", partial.GetProperty("status").GetString());
        Assert.Equal(1, partial.GetProperty("pendingCount").GetInt32());
        Assert.Equal(1, partial.GetProperty("disposedCount").GetInt32());
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", results with { requestId = Guid.NewGuid(), version = 4 }),
            HttpStatusCode.Conflict, "DISPOSAL_RESULT_ALREADY_RECORDED");

        var active = await Read(await f.Manager.GetAsync($"{deviceRoot}?search={disposed}"));
        Assert.Empty(active.GetProperty("items").EnumerateArray());
        var archived = await Read(await f.Manager.GetAsync($"{deviceRoot}?search={disposed}&availability=Disposed"));
        Assert.Equal(1, archived.GetProperty("totalCount").GetInt32());
        var found = await Read(await f.Staff.GetAsync($"{deviceRoot}/by-barcode/{barcode}"));
        Assert.Equal(code, found.GetProperty("disposalCode").GetString());
        Assert.Equal("Disposed", found.GetProperty("availability").GetString());
        Assert.Equal(0, found.GetProperty("quantity").GetInt32());
        Assert.Equal("Damaged", found.GetProperty("condition").GetString());
        Assert.Equal("Unspecified", found.GetProperty("useState").GetString());
        Assert.Empty(found.GetProperty("reservations").EnumerateArray());

        var timeline = await Read(await f.Manager.GetAsync($"/api/v1/history/devices?eventType=DISPOSAL&deviceCode={disposed}"));
        var entry = Assert.Single(timeline.GetProperty("items").EnumerateArray());
        Assert.Equal("DEVICE_DISPOSED", entry.GetProperty("actionCode").GetString());
        Assert.EndsWith(code, entry.GetProperty("documentPath").GetString());
        Assert.Contains("BB-07", entry.GetProperty("afterData").GetString());
        var hidden = await Read(await f.ForeignStaff.GetAsync($"{deviceRoot}/{disposed}/history?eventType=DISPOSAL"));
        var hiddenEntry = Assert.Single(hidden.GetProperty("items").EnumerateArray());
        foreach (var field in new[] { "businessCode", "documentPath", "actorAccountCode", "actorFullName", "beforeData", "afterData" })
            Assert.Equal(JsonValueKind.Null, hiddenEntry.GetProperty(field).ValueKind);

        foreach (var line in new object[] { new { existingDeviceCode = disposed }, new { deviceCode = disposed, name = "Máy nhập lại", categoryCode = "CAT_ROLE" } })
            await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-receipts", new
            {
                supplierCode = "TL_SUPPLIER", requestingDepartmentCode = "PB_TARGET",
                deliveryDate = "2026-10-21", deliveryBatch = "1", items = new[] { line }
            }), HttpStatusCode.Conflict, "DEVICE_DISPOSED");
        var unreceived = await Read(await f.Staff.GetAsync($"{deviceRoot}?availability=NotReceived&search={disposed}"));
        Assert.Empty(unreceived.GetProperty("items").EnumerateArray());
        Assert.Equal(0, (await Read(await f.Staff.GetAsync(inventoryPicker))).GetProperty("totalCount").GetInt32());
        Assert.Empty((await Read(await f.Manager.GetAsync($"/api/v1/repair-requests/devices?search={disposed}"))).EnumerateArray());
        await Expect(await f.Manager.PostAsJsonAsync("/api/v1/repair-requests", new
        {
            requestId = Guid.NewGuid(), title = "Yêu cầu sửa", lines = new[] { new { deviceCode = disposed, description = "Kiểm tra" } }
        }), HttpStatusCode.Conflict, "DEVICE_DISPOSED");

        await Expect(await f.Manager.PostAsJsonAsync(route + "/results", new
        {
            requestId = Guid.NewGuid(), version = 4, items = new[] { new { deviceCode = changed, resultStatus = "NotPerformed", reason = "Bàn giao hoãn" } }
        }), HttpStatusCode.NoContent);
        var completed = await Read(await f.Staff.GetAsync(route));
        Assert.Equal("Completed", completed.GetProperty("status").GetString());
        Assert.Equal(1, completed.GetProperty("notPerformedCount").GetInt32());
        await f.InDb(async db =>
        {
            var session = await db.Set<DeviceDamageSession>().SingleAsync();
            Assert.NotNull(session.ClosedAt);
            Assert.Equal(2, session.Version);
            Assert.NotNull(session.ClosedByAccountId);
            var hold = await db.DeviceOperationHolds.SingleAsync();
            Assert.Equal(DeviceOperationKind.Loan, hold.OperationKind);
            Assert.Equal(1, (await db.Devices.SingleAsync(x => x.DeviceCode == changed)).Quantity);
        });
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        using (response)
        {
            var json = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == status, $"{response.StatusCode}: {json}");
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
    }

    private static async Task Expect(HttpResponseMessage response, HttpStatusCode status, string? code = null)
    {
        using (response)
        {
            var json = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == status, $"{response.StatusCode}: {json}");
            if (code is not null)
                Assert.Equal(code, JsonSerializer.Deserialize<JsonElement>(json).GetProperty("code").GetString());
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.Devices;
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

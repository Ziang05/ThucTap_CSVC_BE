using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.Devices;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.ServiceOrders;
using CSVC.Core.DamageReports;
using CSVC.Core.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace CSVC.API.Tests;

public sealed class DeviceDisposalApiTests
{
    private const string Root = "/api/v1/device-disposals";

    [PostgreSqlFact]
    public async Task Picker_filters_and_sorts_selectable_and_blocked_devices_before_paging()
    {
        await using var fixture = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        await fixture.InDb(async db =>
        {
            var first = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-001");
            var second = await db.Devices.SingleAsync(x => x.DeviceCode == "TB-ROLE-002");
            var area = new CSVC.Core.Areas.Area { Code = "TL-DEPOT", Name = "Kho thiết bị" };
            var category = new CSVC.Core.DeviceCategories.DeviceCategory { DisplayCode = "TL-CATEGORY", Name = "Thiết bị kiểm thử" };
            db.AddRange(area, category);
            first.Name = "Zulu";
            first.Condition = DeviceCondition.Damaged;
            first.AreaId = area.Id;
            first.CategoryId = category.Id;
            second.Name = "Alpha";
            await db.SaveChangesAsync();
        });

        var route = Root + "/options/devices?pageSize=1";
        var byName = await Read(await fixture.Staff.GetAsync(route + "&sortBy=Name"));
        Assert.Equal(3, byName.GetProperty("totalCount").GetInt32());
        Assert.Equal("TB-ROLE-002", byName.GetProperty("items")[0].GetProperty("deviceCode").GetString());
        var descending = await Read(await fixture.Staff.GetAsync(route + "&sortBy=Name&sortDirection=Desc"));
        Assert.Equal("TB-ROLE-001", descending.GetProperty("items")[0].GetProperty("deviceCode").GetString());
        var filtered = await Read(await fixture.Staff.GetAsync(route + "&condition=Damaged&categoryCode=tl-category&areaCode=tl-depot&search=Zulu"));
        Assert.Equal(1, filtered.GetProperty("totalCount").GetInt32());
        Assert.Equal("Thiết bị kiểm thử", filtered.GetProperty("items")[0].GetProperty("categoryName").GetString());
        var excluded = await Read(await fixture.Staff.GetAsync(route + "&condition=Good&areaCode=TL-DEPOT"));
        Assert.Equal(0, excluded.GetProperty("totalCount").GetInt32());
        var blocked = await Read(await fixture.Staff.GetAsync(route + "&selectable=false&departmentCode=PB_TARGET"));
        Assert.Equal(1, blocked.GetProperty("totalCount").GetInt32());
        Assert.Equal("OutsideEquipmentDepartment", blocked.GetProperty("items")[0].GetProperty("blockReason").GetString());
        await Expect(await fixture.Staff.GetAsync(route + "&sortBy=999"), HttpStatusCode.BadRequest);
    }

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
        Assert.Equal(3, options.GetProperty("totalCount").GetInt32());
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
        var mixed = await CreateDraft("TB-ROLE-002", "TB-ROLE-001");
        var submission = new { requestId = Guid.NewGuid(), version = 1 };
        var winnerRequests = await Task.WhenAll(
            fixture.Staff.PostAsJsonAsync(first + "/submit-draft", submission),
            fixture.Staff.PostAsJsonAsync(second + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }));
        var firstWon = winnerRequests[0].StatusCode == HttpStatusCode.NoContent;
        var winner = firstWon ? first : second;
        var loser = firstWon ? second : first;
        await Expect(winnerRequests[firstWon ? 0 : 1], HttpStatusCode.NoContent);
        await Expect(winnerRequests[firstWon ? 1 : 0], HttpStatusCode.Conflict, "DEVICE_BUSY");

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
        Assert.Equal("Held", Assert.Single(setCode.GetProperty("items").EnumerateArray()).GetProperty("blockReason").GetString());
        await Expect(await fixture.Staff.PostAsJsonAsync(Root, new { requestId = Guid.NewGuid(), deviceCodes = new[] { "TB-ROLE-001" } }),
            HttpStatusCode.Conflict, "DEVICE_BUSY");
        var empty = await CreateDraft();
        await Expect(await fixture.Staff.PutAsJsonAsync(empty + "/draft",
            new { requestId = Guid.NewGuid(), version = 1, deviceCodes = new[] { "TB-ROLE-002", "TB-ROLE-001" } }),
            HttpStatusCode.Conflict, "DEVICE_BUSY");
        Assert.Empty((await Read(await fixture.Staff.GetAsync(empty))).GetProperty("items").EnumerateArray());
        await Expect(await fixture.Staff.PutAsJsonAsync(loser + "/draft",
            new { requestId = Guid.NewGuid(), version = 1, reason = "Vẫn giữ dòng cũ", deviceCodes = new[] { "TB-ROLE-001" } }),
            HttpStatusCode.NoContent);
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
    public async Task Creator_can_withdraw_pending_disposal_and_resubmit()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        var draft = await Read(await f.Staff.PostAsJsonAsync(Root, new
        {
            requestId = Guid.NewGuid(), reason = "Thiết bị xuống cấp", deviceCodes = new[] { "TB-ROLE-001" }
        }), HttpStatusCode.Created);
        var route = Root + "/" + draft.GetProperty("disposalCode").GetString();
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }), HttpStatusCode.NoContent);

        var withdrawal = new { requestId = Guid.NewGuid(), version = 2 };
        await Expect(await f.Manager.PostAsJsonAsync(route + "/withdraw", withdrawal), HttpStatusCode.Forbidden);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/withdraw", withdrawal), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/withdraw", withdrawal), HttpStatusCode.NoContent);
        var reopened = await Read(await f.Staff.GetAsync(route));
        Assert.Equal("Draft", reopened.GetProperty("status").GetString());
        Assert.Equal(3, reopened.GetProperty("version").GetInt32());
        Assert.Single(reopened.GetProperty("items").EnumerateArray());

        await f.InDb(async db =>
        {
            Assert.Empty(await db.DeviceOperationHolds.ToListAsync());
            var recorded = await db.Set<DeviceDisposalEvent>().SingleAsync(x => x.RequestId == withdrawal.requestId);
            Assert.Equal(DeviceDisposalEventAction.Withdrawn, recorded.Action);
        });

        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", new { requestId = Guid.NewGuid(), version = 3 }), HttpStatusCode.NoContent);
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

    [PostgreSqlFact]
    public async Task Open_repair_and_unverified_damage_without_holds_do_not_block_disposal()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        const string deviceCode = "TB-ROLE-001";
        await Expect(await f.Manager.PostAsJsonAsync("/api/v1/repair-requests", new
        {
            requestId = Guid.NewGuid(), title = "Yêu cầu đang mở",
            lines = new[] { new { deviceCode, description = "Kiểm tra" } }
        }), HttpStatusCode.Created);
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/damage-reports", new
        {
            requestId = Guid.NewGuid(), deviceCode, incidentType = "DAMAGE", incidentDescription = "Máy hỏng"
        }), HttpStatusCode.Created);
        var options = await Read(await f.Staff.GetAsync($"{Root}/options/devices?search={deviceCode}&selectable=true"));
        Assert.Equal(JsonValueKind.Null, Assert.Single(options.GetProperty("items").EnumerateArray()).GetProperty("blockReason").ValueKind);
        var route = await CreateDraft(f, [deviceCode]);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }), HttpStatusCode.NoContent);
        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve",
            new { requestId = Guid.NewGuid(), version = 2, decisionReference = "QD-OPEN" }), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", new
        {
            requestId = Guid.NewGuid(), version = 3,
            items = new[] { new { deviceCode, resultStatus = "Disposed", performedAt = f.Host.Clock.GetUtcNow(), evidenceReference = "BB-OPEN" } }
        }), HttpStatusCode.NoContent);
        var archived = await Read(await f.Staff.GetAsync($"{Root}/options/devices?search={deviceCode}&selectable=false"));
        Assert.Equal("Disposed", Assert.Single(archived.GetProperty("items").EnumerateArray()).GetProperty("blockReason").GetString());
    }

    [PostgreSqlFact]
    public async Task Disposal_submission_and_loan_or_service_approval_cannot_claim_the_same_device()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        const string loanDevice = "TB-ROLE-001";
        var loan = await f.CreateLoan(f.Department, loanDevice);
        var loanRoute = "/api/v1/device-loans/" + loan.GetProperty("loanCode").GetString();
        var first = await CreateDraft(f, [loanDevice]);
        var loanRace = await Race(
            () => f.Staff.PostAsJsonAsync(first + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }),
            () => f.Staff.PostAsJsonAsync(loanRoute + "/approve", new { version = 1 }));
        await AssertSingleWinner(loanRace);
        await f.InDb(async db =>
        {
            var hold = await db.DeviceOperationHolds.SingleAsync(h => h.DeviceCode == loanDevice);
            Assert.Equal(loanRace[0].StatusCode == HttpStatusCode.NoContent ? DeviceOperationKind.Disposal : DeviceOperationKind.Loan, hold.OperationKind);
        });

        const string serviceDevice = "TB-ROLE-002";
        const string serviceRoot = "/api/v1/service-orders";
        var order = await Read(await f.Staff.PostAsJsonAsync(serviceRoot, new
        {
            requestId = Guid.NewGuid(), orderType = "Maintenance",
            items = new[] { new { deviceCode = serviceDevice, executionMethod = "OnSite", workDescription = "Kiểm tra" } }
        }), HttpStatusCode.Created);
        var serviceRoute = serviceRoot + "/" + order.GetProperty("displayCode").GetString();
        await Expect(await f.Staff.PostAsJsonAsync(serviceRoute + "/submit-draft", new
        {
            requestId = Guid.NewGuid(), version = order.GetProperty("version").GetInt32()
        }), HttpStatusCode.NoContent);
        var pending = await Read(await f.Manager.GetAsync(serviceRoute));
        var second = await CreateDraft(f, [serviceDevice]);
        var serviceRace = await Race(
            () => f.Staff.PostAsJsonAsync(second + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }),
            () => f.Manager.PostAsJsonAsync(serviceRoute + "/approve", new { requestId = Guid.NewGuid(), version = pending.GetProperty("version").GetInt32() }));
        await AssertSingleWinner(serviceRace);
        await f.InDb(async db =>
        {
            var deviceId = await db.Devices.Where(d => d.DeviceCode == serviceDevice).Select(d => d.Id).SingleAsync();
            var disposalWon = serviceRace[0].StatusCode == HttpStatusCode.NoContent;
            Assert.Equal(disposalWon, await db.DeviceOperationHolds.AnyAsync(h => h.DeviceId == deviceId && h.OperationKind == DeviceOperationKind.Disposal));
            Assert.Equal(!disposalWon, await db.Set<ServiceOrderDeviceHold>().AnyAsync(h => h.DeviceId == deviceId));
        });
    }

    [PostgreSqlFact]
    public async Task Approval_and_return_then_competing_results_produce_one_event_per_version()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        const string deviceCode = "TB-ROLE-001";
        var route = await CreateDraft(f, [deviceCode]);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }), HttpStatusCode.NoContent);
        var approval = new { requestId = Guid.NewGuid(), version = 2, decisionReference = "QD-RACE" };
        var review = await Race(
            () => f.Manager.PostAsJsonAsync(route + "/approve", approval),
            () => f.Manager.PostAsJsonAsync(route + "/return-for-revision", new { requestId = Guid.NewGuid(), version = 2, reason = "Đối chiếu" }));
        await AssertSingleWinner(review);
        var approved = review[0].StatusCode == HttpStatusCode.NoContent;
        var state = await Read(await f.Staff.GetAsync(route));
        Assert.Equal(3, state.GetProperty("version").GetInt32());
        Assert.Equal(approved ? "Approved" : "Draft", state.GetProperty("status").GetString());
        await f.InDb(async db =>
        {
            Assert.Equal(approved ? 1 : 0, await db.DeviceOperationHolds.CountAsync());
            Assert.Equal(3, await db.DeviceDisposalEvents.CountAsync());
        });
        if (!approved)
        {
            await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", new { requestId = Guid.NewGuid(), version = 3 }), HttpStatusCode.NoContent);
            approval = approval with { requestId = Guid.NewGuid(), version = 4 };
            await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", approval), HttpStatusCode.NoContent);
        }

        var items = new[] { new { deviceCode, resultStatus = "Disposed", performedAt = f.Host.Clock.GetUtcNow(), evidenceReference = "BB-RACE" } };
        var first = new { requestId = Guid.NewGuid(), version = approval.version + 1, items };
        var second = first with { requestId = Guid.NewGuid() };
        var results = await Race(
            () => f.Staff.PostAsJsonAsync(route + "/results", first),
            () => f.Manager.PostAsJsonAsync(route + "/results", second));
        await AssertSingleWinner(results);
        var creatorWon = results[0].StatusCode == HttpStatusCode.NoContent;
        var winner = creatorWon ? f.Staff : f.Manager;
        var winningRequest = creatorWon ? first : second;
        await Expect(await winner.PostAsJsonAsync(route + "/results", winningRequest), HttpStatusCode.NoContent);
        await Expect(await winner.PostAsJsonAsync(route + "/results", winningRequest with
        {
            items = [items[0] with { evidenceReference = "BB-DIFFERENT" }]
        }), HttpStatusCode.Conflict, "IDEMPOTENCY_CONFLICT");
        await f.InDb(async db =>
        {
            Assert.Empty(await db.DeviceOperationHolds.ToListAsync());
            Assert.Equal(0, (await db.Devices.SingleAsync(d => d.DeviceCode == deviceCode)).Quantity);
            var resultEvent = await db.DeviceDisposalEvents.SingleAsync(e => e.Action == DeviceDisposalEventAction.ResultsRecorded);
            Assert.Equal(resultEvent.Id, (await db.DeviceDisposalItems.SingleAsync()).ResultEventId);
            Assert.Equal(winningRequest.version + 1, resultEvent.VersionAfter);
        });
    }

    [PostgreSqlFact]
    public async Task Maximum_batch_rolls_back_when_last_line_loses_its_hold_and_records_once_after_correction()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        var codes = Enumerable.Range(1, 200).Select(n => $"TB-BATCH-{n:000}").ToArray();
        var lastCode = codes[^1];
        await f.InDb(async db =>
        {
            var template = await db.Devices.SingleAsync(d => d.DeviceCode == "TB-ROLE-001");
            foreach (var code in codes)
            {
                db.Add(new DeviceIdentity { DeviceCode = code, Barcode = code, ReservedAt = f.Host.Clock.GetUtcNow() });
                db.Add(new Device
                {
                    DeviceCode = code, Barcode = code, Name = code, DepartmentId = template.DepartmentId, CategoryId = template.CategoryId,
                    ResponsibleAccountId = template.ResponsibleAccountId, Quantity = 1, UseState = DeviceUseState.InStorage
                });
            }
            await db.SaveChangesAsync();
        });
        var route = await CreateDraft(f, codes);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }), HttpStatusCode.NoContent);
        await Expect(await f.Manager.PostAsJsonAsync(route + "/approve", new { requestId = Guid.NewGuid(), version = 2, decisionReference = "QD-200" }), HttpStatusCode.NoContent);
        Guid owner = default;
        var competingId = Guid.NewGuid();
        await f.InDb(async db =>
        {
            var hold = await db.DeviceOperationHolds.SingleAsync(h => h.DeviceCode == lastCode);
            owner = hold.OperationId;
            hold.OperationKind = DeviceOperationKind.Loan;
            hold.OperationId = competingId;
            await db.SaveChangesAsync();
        });
        var items = codes.Select(deviceCode => new { deviceCode, resultStatus = "Disposed", performedAt = f.Host.Clock.GetUtcNow(), evidenceReference = "BB-200" }).ToArray();
        var request = new { requestId = Guid.NewGuid(), version = 3, items };
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", request), HttpStatusCode.Conflict, "DISPOSAL_HOLD_LOST");
        await f.InDb(async db =>
        {
            Assert.Equal(200, await db.Devices.CountAsync(d => codes.Contains(d.DeviceCode) && d.Quantity == 1 && d.DisposedAt == null));
            Assert.Equal(200, await db.DeviceDisposalItems.CountAsync(i => i.ResultStatus == DeviceDisposalResultStatus.Pending));
            Assert.Equal(3, await db.DeviceDisposalEvents.CountAsync());
            Assert.Equal(200, await db.DeviceOperationHolds.CountAsync());
            var hold = await db.DeviceOperationHolds.SingleAsync(h => h.DeviceCode == lastCode);
            Assert.Equal(competingId, hold.OperationId);
            hold.OperationKind = DeviceOperationKind.Disposal;
            hold.OperationId = owner;
            await db.SaveChangesAsync();
        });
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", request), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(route + "/results", request), HttpStatusCode.NoContent);
        await f.InDb(async db =>
        {
            Assert.Equal(200, await db.Devices.CountAsync(d => codes.Contains(d.DeviceCode) && d.Quantity == 0 && d.DisposedAt != null));
            var resultEvent = await db.DeviceDisposalEvents.SingleAsync(e => e.Action == DeviceDisposalEventAction.ResultsRecorded);
            Assert.Equal(200, await db.DeviceDisposalItems.CountAsync(i => i.ResultEventId == resultEvent.Id));
            Assert.Equal(4, resultEvent.VersionAfter);
            Assert.Empty(await db.DeviceOperationHolds.ToListAsync());
        });
    }

    private static async Task<string> CreateDraft(EquipmentStaffWorkflowTests.Fixture fixture, string[] deviceCodes)
    {
        var draft = await Read(await fixture.Staff.PostAsJsonAsync(Root,
            new { requestId = Guid.NewGuid(), reason = "Thanh lý thiết bị", deviceCodes }), HttpStatusCode.Created);
        return Root + "/" + draft.GetProperty("disposalCode").GetString();
    }

    [PostgreSqlFact]
    public async Task Stale_recovery_does_not_reserve_a_device_back_in_equipment_custody()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        const string deviceCode = "TB-ROLE-001";
        const string transfers = "/api/v1/device-transfers";
        await f.PrepareRecovery(DeviceCondition.Good);
        var recovery = await Read(await f.Manager.PostAsJsonAsync(transfers + "/recovery-orders", new
        {
            requestId = Guid.NewGuid(), sourceDepartmentCode = "PB_TARGET", targetResponsibleAccountCode = "TK_MANAGER",
            reason = "Thu hồi về thiết bị", items = new[] { new { deviceCode } }
        }), HttpStatusCode.Created);
        var recoveryRoute = transfers + "/" + recovery.GetProperty("transferCode").GetString();
        await f.InDb(async db =>
        {
            var device = await db.Devices.SingleAsync(d => d.DeviceCode == deviceCode);
            device.DepartmentId = (await db.Departments.SingleAsync(d => d.Code == "PB_TEST")).Id;
            await db.SaveChangesAsync();
        });
        var disposal = await CreateDraft(f, [deviceCode]);
        var responses = await Race(
            () => f.Staff.PostAsJsonAsync(disposal + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }),
            () => f.Department.PostAsJsonAsync(recoveryRoute + "/confirm-recovery-intent", new { version = 1 }));
        await Expect(responses[0], HttpStatusCode.NoContent);
        await Expect(responses[1], HttpStatusCode.Conflict, "DEVICE_NOT_IN_SOURCE_DEPARTMENT");
        await f.InDb(async db =>
        {
            var hold = await db.DeviceOperationHolds.SingleAsync(h => h.DeviceCode == deviceCode);
            Assert.Equal(DeviceOperationKind.Disposal, hold.OperationKind);
            Assert.Equal(2, await db.DeviceDisposalEvents.CountAsync());
        });
    }

    private static Task<HttpResponseMessage[]> Race(Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpResponseMessage> Send(Func<Task<HttpResponseMessage>> request)
        {
            await start.Task;
            return await request();
        }
        var responses = Task.WhenAll(Send(first), Send(second));
        start.SetResult();
        return responses;
    }

    [PostgreSqlFact]
    public async Task Published_inventory_can_record_disposed_device_while_draft_and_new_plans_exclude_it()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        const string code = "TB-ROLE-001";
        const string inventories = "/api/v1/inventory-slips";
        Guid deviceId = default, departmentId = default, staffId = default;
        await f.InDb(async db =>
        {
            var device = await db.Devices.SingleAsync(d => d.DeviceCode == code);
            deviceId = device.Id;
            departmentId = device.DepartmentId;
            staffId = (await db.Accounts.SingleAsync(a => a.AccountCode == "TK_STAFF")).Id;
            var session = await db.AuthSessions.SingleAsync(s => s.AccountId == staffId);
            session.ExpiresAt = f.Host.Clock.GetUtcNow().AddDays(5);
            await db.SaveChangesAsync();
        });
        var start = f.Host.Clock.GetUtcNow().AddDays(4);
        var planBody = new
        {
            requestId = Guid.NewGuid(), departmentId, plannedStartAt = start, deviceIds = (Guid[]?)[deviceId], assigneeAccountIds = new[] { staffId }
        };
        var created = await Read(await f.Staff.PostAsJsonAsync(inventories, planBody), HttpStatusCode.Created);
        var draft = await Read(await f.Staff.PostAsJsonAsync(inventories, planBody with { requestId = Guid.NewGuid() }), HttpStatusCode.Created);
        var plan = created.GetProperty("plan");
        var draftPlan = draft.GetProperty("plan");
        var publishedRoute = $"{inventories}/{plan.GetProperty("slipId").GetGuid()}";
        var published = await Read(await f.Manager.PostAsJsonAsync($"{publishedRoute}/revisions/{plan.GetProperty("revisionId").GetGuid()}/publish",
            new { requestId = Guid.NewGuid(), expectedVersion = plan.GetProperty("version").GetInt32() }));

        var disposal = await CreateDraft(f, [code]);
        await Expect(await f.Staff.PostAsJsonAsync(disposal + "/submit-draft", new { requestId = Guid.NewGuid(), version = 1 }), HttpStatusCode.NoContent);
        await Expect(await f.Manager.PostAsJsonAsync(disposal + "/approve", new { requestId = Guid.NewGuid(), version = 2, decisionReference = "QD-KIEM-KE" }), HttpStatusCode.NoContent);
        await Expect(await f.Staff.PostAsJsonAsync(disposal + "/results", new
        {
            requestId = Guid.NewGuid(), version = 3,
            items = new[] { new { deviceCode = code, resultStatus = "Disposed", performedAt = f.Host.Clock.GetUtcNow(), evidenceReference = "BB-KIEM-KE" } }
        }), HttpStatusCode.NoContent);
        await Expect(await f.Manager.PostAsJsonAsync($"{inventories}/{draftPlan.GetProperty("slipId").GetGuid()}/revisions/{draftPlan.GetProperty("revisionId").GetGuid()}/publish",
            new { requestId = Guid.NewGuid(), expectedVersion = draftPlan.GetProperty("version").GetInt32() }), HttpStatusCode.Conflict, "DEVICE_DISPOSED");
        var newPlan = await Read(await f.Staff.PostAsJsonAsync(inventories, planBody with { requestId = Guid.NewGuid(), deviceIds = null }), HttpStatusCode.Created);
        Assert.DoesNotContain(newPlan.GetProperty("plan").GetProperty("items").EnumerateArray(), item => item.GetProperty("deviceCode").GetString() == code);

        f.Host.Clock.Advance(TimeSpan.FromDays(4));
        var publishedPlan = published.GetProperty("plan");
        await Read(await f.Staff.PostAsJsonAsync(publishedRoute + "/start",
            new { requestId = Guid.NewGuid(), expectedVersion = publishedPlan.GetProperty("version").GetInt32() }));
        var item = Assert.Single(publishedPlan.GetProperty("items").EnumerateArray());
        Assert.Equal(1, item.GetProperty("quantity").GetInt32());
        var observation = await Read(await f.Staff.PostAsJsonAsync($"{publishedRoute}/items/{item.GetProperty("id").GetGuid()}/results",
            new { requestId = Guid.NewGuid(), exists = false }));
        Assert.False(observation.GetProperty("exists").GetBoolean());
        await f.InDb(async db =>
        {
            var device = await db.Devices.SingleAsync(d => d.Id == deviceId);
            Assert.NotNull(device.DisposedAt);
            Assert.Equal(0, device.Quantity);
        });
    }

    private static async Task AssertSingleWinner(HttpResponseMessage[] responses)
    {
        try
        {
            var descriptions = await Task.WhenAll(responses.Select(async response => $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}"));
            Assert.True(responses.Count(r => r.StatusCode == HttpStatusCode.NoContent) == 1
                && responses.Count(r => r.StatusCode == HttpStatusCode.Conflict) == 1, string.Join(Environment.NewLine, descriptions));
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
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

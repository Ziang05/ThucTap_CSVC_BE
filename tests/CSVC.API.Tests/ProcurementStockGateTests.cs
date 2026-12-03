using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CSVC.API.Tests;

public sealed class ProcurementStockGateTests
{
    private const string Root = "/api/v1/procurement-requests";
    private const string Materials = "/api/v1/materials";
    private static Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
        => SourceRequestAssignmentTests.Read(response, status);
    private static async Task Expect(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.NoContent)
    { using (response) Assert.True(response.StatusCode == status, await response.Content.ReadAsStringAsync()); }
    private static async Task Catalog(EquipmentStaffWorkflowTests.Fixture f, params string[] codes)
    {
        await Read(await f.Staff.PostAsJsonAsync(Materials + "/units", new { code = "CAI", name = "Piece", decimalPlaces = 0 }));
        foreach (var code in codes)
            await Read(await f.Staff.PostAsJsonAsync(Materials, new { code, name = "Local " + code, unitCode = "CAI", kind = "Material" }));
    }
    private static async Task Stock(EquipmentStaffWorkflowTests.Fixture f, string materialCode, int quantity, string? locationCode = null)
    {
        var receipt = await Read(await f.Staff.PostAsJsonAsync(Materials + "/documents", new {
            requestId = Guid.NewGuid(), kind = "Receipt", reason = "Existing stock", reference = "Supplier receipt",
            lines = new[] { new { materialCode, locationCode, quantity, condition = "New" } }
        }));
        await Expect(await f.Staff.PostAsJsonAsync(Materials + "/documents/" + receipt.GetProperty("summary").GetProperty("code").GetString() + "/post",
            new { requestId = Guid.NewGuid(), version = receipt.GetProperty("summary").GetProperty("version").GetInt32() }));
    }
    private static object Line(string code, string kind, string? catalog = null, int quantity = 1)
        => new { sourceLineCode = code, kind, categoryCode = catalog, description = "Remote " + code, quantity, unit = "CAI" };
    private static async Task<string> Create(EquipmentStaffWorkflowTests.Fixture f, params object[] lines)
    {
        var created = await Read(await f.Manager.PostAsJsonAsync(Root + "/simulated-events", new {
            eventId = Guid.NewGuid(), externalCode = Guid.NewGuid().ToString("N"), sourceVersion = 1, action = "Create",
            request = new { requestType = "Purchase", title = "Stock and catalog gates", requestingDepartmentCode = "PB_TARGET", sourceStatus = "Submitted",
                createdAt = "2026-10-21T08:00:00Z", updatedAt = "2026-10-21T08:01:00Z", lines }
        }));
        var code = created.GetProperty("displayCode").GetString()!;
        await SourceRequestAssignmentTests.Assign(f, code); return code;
    }
    private static async Task<object> Command(EquipmentStaffWorkflowTests.Fixture f, string code, string line, string material)
        => new { requestId = Guid.NewGuid(), version = await SourceRequestAssignmentTests.Version(f, code), lines = new[] { new { sourceLineCode = line, materialCode = material } } };

    [PostgreSqlFact]
    public async Task Mixed_sufficient_stock_counts_all_active_locations_and_rejects_purchase_tracking()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await Catalog(f, "MAT-A");
        await Stock(f, "MAT-A", 2);
        await Read(await f.Manager.PostAsJsonAsync(Materials + "/warehouses", new { code = "K-OTHER", name = "Other QTTB warehouse" }));
        var locations = await Read(await f.Staff.GetAsync(Materials + "/locations"));
        var location = locations.GetProperty("items").EnumerateArray().Single(l => l.GetProperty("warehouseCode").GetString() == "K-OTHER").GetProperty("code").GetString()!;
        await Stock(f, "MAT-A", 2, location);
        var code = await Create(f, Line("E1", "Equipment", "CAT_ROLE"), Line("M1", "Material", "MAT-A", 3));
        var stock = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        Assert.True(stock.GetProperty("canAllocate").GetBoolean());
        Assert.True(stock.GetProperty("canAllocateEquipment").GetBoolean());
        Assert.True(stock.GetProperty("canAllocateMaterials").GetBoolean());
        var material = stock.GetProperty("materialLines")[0];
        Assert.Equal(4, material.GetProperty("stockQuantity").GetDecimal());
        Assert.Equal(2, material.GetProperty("positions").GetArrayLength());
        Assert.Equal(3, material.GetProperty("positions").EnumerateArray().Sum(p => p.GetProperty("quantity").GetDecimal()));
        await Expect(await f.Staff.PostAsJsonAsync(Root + "/" + code + "/track-purchase", new {
            requestId = Guid.NewGuid(), version = await SourceRequestAssignmentTests.Version(f, code)
        }), HttpStatusCode.Conflict);
        await Read(await f.Staff.PostAsJsonAsync(Materials + "/documents", new {
            requestId = Guid.NewGuid(), kind = "Issue", requestCode = code, reason = "Allocate across locations",
            lines = material.GetProperty("positions").EnumerateArray().Select(p => new {
                sourceLineCode = "M1", materialCode = "MAT-A", locationCode = p.GetProperty("locationCode").GetString(),
                quantity = p.GetProperty("quantity").GetDecimal(), condition = "New"
            }).ToArray()
        }));
    }

    [PostgreSqlFact]
    public async Task A_missing_material_catalog_blocks_both_equipment_and_material_allocation()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true);
        await Catalog(f, "MAT-A"); await Stock(f, "MAT-A", 3);
        var code = await Create(f, Line("E1", "Equipment", "CAT_ROLE"), Line("M1", "Material"));
        var stock = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        Assert.False(stock.GetProperty("canAllocate").GetBoolean());
        Assert.True(stock.GetProperty("canAllocateEquipment").GetBoolean());
        Assert.True(stock.GetProperty("materialLines")[0].GetProperty("catalogMissing").GetBoolean());
        await Expect(await f.Staff.PostAsJsonAsync("/api/v1/device-transfers", new {
            sourceRequestCode = code, sourceDepartmentCode = "PB_TEST", targetDepartmentCode = "PB_TARGET", targetResponsibleAccountCode = "TK_DEPARTMENT",
            reason = "Unresolved materials", items = new[] { new { sourceLineCode = "E1", deviceCode = "TB-ROLE-001" } }
        }), HttpStatusCode.Conflict);
        await Expect(await f.Staff.PostAsJsonAsync(Materials + "/documents", new {
            requestId = Guid.NewGuid(), kind = "Issue", requestCode = code, reason = "Unresolved catalog",
            lines = new[] { new { sourceLineCode = "M1", materialCode = "MAT-A", quantity = 1, condition = "New" } }
        }), HttpStatusCode.Conflict);
    }

    [PostgreSqlFact]
    public async Task Multiple_catalog_choices_persist_per_line_across_reloads_and_only_unlock_after_every_line_is_resolved()
    {
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync();
        await Catalog(f, "MAT-A", "MAT-B", "MAT-C");
        foreach (var material in new[] { "MAT-A", "MAT-B", "MAT-C" }) await Stock(f, material, 2);
        var code = await Create(f, Line("M1", "Material"), Line("M2", "Material"), Line("M3", "Material"));
        await PurchaseTrackingTests.Track(f, code);
        var route = Root + "/" + code + "/catalogs";
        var first = await Command(f, code, "M1", "MAT-A");
        await Expect(await f.Manager.PostAsJsonAsync(route, first), HttpStatusCode.Forbidden);
        await Read(await f.Staff.PostAsJsonAsync(route, first));
        await Read(await f.Staff.PostAsJsonAsync(route, first)); // replay
        await Expect(await f.Staff.PostAsJsonAsync(route, new { requestId = Guid.NewGuid(), version = 1,
            lines = new[] { new { sourceLineCode = "M2", materialCode = "MAT-B" } } }), HttpStatusCode.Conflict);
        await Read(await f.Staff.PostAsJsonAsync(route, await Command(f, code, "M2", "MAT-B")));
        var partial = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        var rows = partial.GetProperty("materialLines");
        Assert.Equal("MAT-A", rows[0].GetProperty("materialCode").GetString());
        Assert.Equal("MAT-B", rows[1].GetProperty("materialCode").GetString());
        Assert.True(rows[2].GetProperty("catalogMissing").GetBoolean());
        Assert.False(partial.GetProperty("canAllocate").GetBoolean());
        await Read(await f.Staff.PostAsJsonAsync(route, await Command(f, code, "M3", "MAT-C")));
        var complete = await Read(await f.Staff.GetAsync(Root + "/" + code + "/stock"));
        Assert.True(complete.GetProperty("canAllocate").GetBoolean());
        Assert.Equal(new[] { "MAT-A", "MAT-B", "MAT-C" }, complete.GetProperty("materialLines").EnumerateArray().Select(l => l.GetProperty("materialCode").GetString()).ToArray());
        var detail = await Read(await f.Staff.GetAsync(Root + "/" + code));
        Assert.Equal("AwaitingHandover", detail.GetProperty("summary").GetProperty("status").GetString());
        Assert.Equal(new[] { "MAT-A", "MAT-B", "MAT-C" }, detail.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("materialCode").GetString()).ToArray());
        Assert.All(detail.GetProperty("lines").EnumerateArray(), l => Assert.False(l.GetProperty("catalogMissing").GetBoolean()));
        await Expect(await f.Staff.PostAsJsonAsync(Materials + "/documents", new {
            requestId = Guid.NewGuid(), kind = "Receipt", requestCode = code, reason = "Wrong catalog for second source line",
            lines = new[] { new { sourceLineCode = "M2", materialCode = "MAT-A", quantity = 1, condition = "New" } }
        }), HttpStatusCode.BadRequest);
        await Read(await f.Staff.PostAsJsonAsync(Materials + "/documents", new {
            requestId = Guid.NewGuid(), kind = "Issue", requestCode = code, reason = "All catalogs resolved",
            lines = new[] {
                new { sourceLineCode = "M1", materialCode = "MAT-A", quantity = 1, condition = "New" },
                new { sourceLineCode = "M2", materialCode = "MAT-B", quantity = 1, condition = "New" },
                new { sourceLineCode = "M3", materialCode = "MAT-C", quantity = 1, condition = "New" }
            }
        }));
    }
}

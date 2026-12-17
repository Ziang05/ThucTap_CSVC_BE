using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.DeviceDisposals;
using CSVC.Core.Devices;
using CSVC.UseCases.Abstractions.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CSVC.API.Tests;

// Opt-in fixture server for the real browser suite. No test endpoints or test
// accounts are registered in the application assembly or the published image.
public sealed class ProcurementBrowserHostTests
{
    [ProcurementBrowserHostFact, Trait("Category", "BrowserHost")]
    public async Task Serve_isolated_procurement_browser_fixture_and_drop_its_database_afterwards()
    {
        var directory = Path.GetFullPath(Environment.GetEnvironmentVariable("CSVC_BROWSER_STATE_DIRECTORY")!);
        Directory.CreateDirectory(directory);
        var ready = Path.Combine(directory, "ready.json");
        var done = Path.Combine(directory, "done.json");
        Assert.False(File.Exists(ready) || File.Exists(done), "Use a fresh state directory for each browser run.");
        await using var f = await EquipmentStaffWorkflowTests.Fixture.CreateAsync(stockInStorage: true, browserPort: 18086);
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var hasher = scope.ServiceProvider.GetRequiredService<IAccountPasswordHasher>();
            await f.InDb(async db => {
                (await db.Accounts.SingleAsync(a => a.AccountCode == "TK_DEPARTMENT")).PasswordHash = hasher.Hash("OriginalPass123!");
                await db.SaveChangesAsync();
            });
        }
        await f.InDb(async db => { db.Add(new CSVC.Core.Suppliers.Supplier { DisplayCode = "NCC_BROWSER", Name = "Browser supplier" }); await db.SaveChangesAsync(); });
        await SourceRequestAssignmentTests.Read(await f.Staff.PostAsJsonAsync("/api/v1/materials/units", new { code = "CAI", name = "Piece", decimalPlaces = 2 }));
        await SourceRequestAssignmentTests.Read(await f.Staff.PostAsJsonAsync("/api/v1/materials", new { code = "MAT-BROWSER", name = "Browser paper", unitCode = "CAI", kind = "Material" }));
        var receipt = await SourceRequestAssignmentTests.Read(await f.Staff.PostAsJsonAsync("/api/v1/materials/documents", new {
            requestId = Guid.NewGuid(), kind = "Receipt", reason = "Browser stock", lines = new[] { new { materialCode = "MAT-BROWSER", quantity = 1.5m } }
        }));
        var posted = await f.Staff.PostAsJsonAsync("/api/v1/materials/documents/" + receipt.GetProperty("summary").GetProperty("code").GetString() + "/post", new { requestId = Guid.NewGuid(), version = 1 });
        Assert.True(posted.IsSuccessStatusCode, await posted.Content.ReadAsStringAsync());
        // Match the seconds precision of the browser's datetime-local control.
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        f.Host.Clock.Advance(now - f.Host.Clock.GetUtcNow());
        if (Environment.GetEnvironmentVariable("CSVC_DISPOSAL_BENCHMARK") == "1")
            await SeedDisposalBenchmarkAsync(f, now);
        await File.WriteAllTextAsync(ready, JsonSerializer.Serialize(new { apiUrl = "http://localhost:18086/api/v1" }));
        var deadline = DateTime.UtcNow.AddMinutes(20);
        while (!File.Exists(done) && DateTime.UtcNow < deadline) await System.Threading.Tasks.Task.Delay(500);
        Assert.True(File.Exists(done), "Browser runner did not finish within 20 minutes.");
        using var outcome = JsonDocument.Parse(await File.ReadAllTextAsync(done));
        Assert.True(outcome.RootElement.GetProperty("success").GetBoolean(), "Browser assertions failed; see the frontend Playwright report.");
    }

    private static Task SeedDisposalBenchmarkAsync(EquipmentStaffWorkflowTests.Fixture fixture, DateTimeOffset now)
        => fixture.InDb(async db =>
        {
            var template = await db.Devices.AsNoTracking().SingleAsync(device => device.DeviceCode == "TB-ROLE-001");
            var owner = await db.Accounts.SingleAsync(account => account.AccountCode == "TK_STAFF");
            var department = await db.Departments.SingleAsync(department => department.Id == template.DepartmentId);
            var firstDevices = new List<DisposalDeviceSnapshot>(20);
            var stock = 10_000 - await db.Devices.CountAsync();
            for (var number = 1; number <= stock; number++)
            {
                var code = $"TB-PERF-{number:00000}";
                var device = new Device
                {
                    DeviceCode = code, Barcode = code, Name = code, CategoryId = template.CategoryId,
                    DepartmentId = template.DepartmentId, ResponsibleAccountId = template.ResponsibleAccountId,
                    Quantity = 1, UseState = DeviceUseState.InStorage
                };
                db.Add(new DeviceIdentity { DeviceCode = code, Barcode = code, ReservedAt = now });
                db.Add(device);
                if (firstDevices.Count < 20)
                    firstDevices.Add(new(device.Id, code, code, department.Id, department.Code, null, null, DeviceCondition.Good));
                if (number % 500 == 0 || number == stock)
                {
                    await db.SaveChangesAsync();
                    db.ChangeTracker.Clear();
                }
            }

            for (var number = 0; number < 1_000; number++)
            {
                var draft = new DeviceDisposal($"TL-PERF-{number:0000}", owner.Id, now, "Nghiệm thu tải", null);
                draft.ReplaceDraftItems(number == 0 ? firstDevices : [firstDevices[number % firstDevices.Count]]);
                db.Add(draft);
            }
            await db.SaveChangesAsync();
        });
}

public sealed class ProcurementBrowserHostFactAttribute : FactAttribute
{
    public ProcurementBrowserHostFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CSVC_BROWSER_STATE_DIRECTORY")))
            Skip = "Opt-in browser fixture: run npm run test:e2e:procurement in the frontend repository.";
    }
}

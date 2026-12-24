using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CSVC.Core.Common;
using CSVC.Core.DamageReports;
using CSVC.Core.DeviceCategories;
using CSVC.Core.Devices;
using CSVC.Core.ServiceOrders;
using CSVC.Infrastructure.Persistence;
using CSVC.UseCases.History;
using CSVC.UseCases.History.DTOs;
using Microsoft.Extensions.DependencyInjection;

namespace CSVC.API.Tests;

public sealed class ActivityHistoryTests
{
    [PostgreSqlFact]
    public async Task All_activity_sources_support_postgres_filter_sort_paging_actions_and_missing_details()
    {
        await using var database = await AccountTestDatabase.CreateAsync();
        await using var host = new AccountApiTestHost(database.ConnectionString);
        var seed = await host.SeedAsync();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ManagerToken);
        await using var scope = host.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IActivityHistoryRepository>();
        foreach (var category in ActivityHistoryCategories.All)
        {
            // Exercise provider translation directly as well as HTTP authorization and binding.
            foreach (var sort in Enum.GetValues<HistorySortBy>())
                await repository.ListAsync(category, new HistoryQuery { SortBy = sort, Outcome = AuditOutcome.Success, Search = "literal%_", ActionCode = "CREATE" }, seed.Manager, true, default);
            await GetAsync(client, $"/api/v1/history/activity/{category}?pageSize=1");
            await GetAsync(client, $"/api/v1/history/activity/{category}/actions");
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/history/activity/{category}/{Guid.NewGuid()}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/history/activity/unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/history/activity/exports?pageSize=101")).StatusCode);
    }

    [PostgreSqlFact]
    public async Task Activity_details_preserve_snapshots_and_staff_cannot_read_other_actors_or_private_orders()
    {
        await using var database = await AccountTestDatabase.CreateAsync();
        await using var host = new AccountApiTestHost(database.ConnectionString);
        var seed = await host.SeedAsync();
        var mine = new ServiceOrder { DisplayCode = "SC-AUDIT-1", OrderType = ServiceOrderType.Repair, CreateRequestId = Guid.NewGuid(), CreateRequestHash = "audit", CreatedByAccountId = seed.Staff, CreatedAt = host.Clock.GetUtcNow() };
        var hidden = new ServiceOrder { DisplayCode = "SC-PRIVATE", OrderType = ServiceOrderType.Repair, Status = ServiceWorkflowStatus.Created, CreateRequestId = Guid.NewGuid(), CreateRequestHash = "private", CreatedByAccountId = seed.Manager, CreatedAt = host.Clock.GetUtcNow(), IsPrivate = true };
        ServiceOrderHistory Event(ServiceOrder order, Guid actor) => new() { ServiceOrderId = order.Id, TargetKey = "ORDER", ActorAccountId = actor, RequestId = Guid.NewGuid(), ActionCode = "CREATE", Outcome = AuditOutcome.Success, OccurredAt = host.Clock.GetUtcNow(), BeforeData = "{\"status\":\"Created\"}", AfterData = "{\"status\":\"InProgress\"}" };
        var own = Event(mine, seed.Staff);
        var other = Event(mine, seed.Manager);
        var secret = Event(hidden, seed.Staff);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CsvcDbContext>();
            var category = new DeviceCategory { DisplayCode = "CAT-AUDIT", Name = "Audit category" };
            var device = new Device { DeviceCode = "TB-AUDIT", Barcode = "BC" + new string('C', 30), Name = "Audit device", CategoryId = category.Id, DepartmentId = seed.Department, Quantity = 1 };
            foreach (var order in new[] { mine, hidden })
            {
                var line = new ServiceOrderItem { ServiceOrderId = order.Id, DeviceId = device.Id, ItemNo = 1, DeviceCodeSnapshot = device.DeviceCode, DeviceNameSnapshot = device.Name, ExecutionMethod = ExecutionMethod.OnSite };
                line.RepairDetail = new RepairItemDetail { ServiceOrderItemId = line.Id };
                order.Items.Add(line);
            }
            db.AddRange(category, device, new DeviceIdentity { DeviceCode = device.DeviceCode, Barcode = device.Barcode, ReservedAt = host.Clock.GetUtcNow() }, mine, hidden, own, other, secret);
            await db.SaveChangesAsync();
        }
        using var staff = host.CreateClient();
        staff.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.StaffToken);
        var list = await GetAsync(staff, "/api/v1/history/activity/repair-orders?actionCode=create&pageSize=1");
        Assert.Equal(1, list.GetProperty("totalCount").GetInt32());
        Assert.Equal(own.Id, list.GetProperty("items")[0].GetProperty("id").GetGuid());
        var detail = await GetAsync(staff, $"/api/v1/history/activity/repair-orders/{own.Id}");
        Assert.Equal("Created", JsonDocument.Parse(detail.GetProperty("beforeData").GetString()!).RootElement.GetProperty("status").GetString());
        Assert.Equal("InProgress", JsonDocument.Parse(detail.GetProperty("afterData").GetString()!).RootElement.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync($"/api/v1/history/activity/repair-orders/{other.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync($"/api/v1/history/activity/repair-orders/{secret.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/v1/history/activity/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/v1/history/activity/inventory-policy/actions")).StatusCode);
        using var manager = host.CreateClient();
        manager.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ManagerToken);
        Assert.Equal(3, (await GetAsync(manager, "/api/v1/history/activity/repair-orders")).GetProperty("totalCount").GetInt32());
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}

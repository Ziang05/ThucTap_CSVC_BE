using CSVC.UseCases.RepairRequests;
using CSVC.UseCases.Common;
using CSVC.UseCases.ServiceOrders.DTOs;
using Microsoft.AspNetCore.Mvc;

namespace CSVC.API.Controllers;

[Route("api/v1/repair-requests")]
public sealed class RepairRequestsController(RepairRequestService service) : AuthenticatedApiControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<RepairRequestSummary>> List(CancellationToken ct) => service.ListAsync(ct);

    [HttpGet("search")]
    public Task<PagedResult<RepairRequestListRow>> Search([FromQuery] RepairRequestSearchQuery query, CancellationToken ct)
        => service.SearchAsync(query, ct);

    [HttpGet("tasks")]
    public Task<PagedResult<RepairTaskRow>> Tasks([FromQuery] RepairTaskQuery query, CancellationToken ct)
        => service.TasksAsync(query, ct);

    [HttpGet("devices")]
    public Task<IReadOnlyList<RepairOption>> Devices([FromQuery] string? search, CancellationToken ct)
        => service.DevicesAsync(search, ct);

    [HttpGet("assignees")]
    public Task<IReadOnlyList<RepairOption>> Assignees(CancellationToken ct) => service.AssigneesAsync(ct);

    [HttpGet("{code}")]
    public Task<RepairRequestDetail> Detail(string code, CancellationToken ct) => service.GetAsync(code, ct);

    [HttpPost]
    public async Task<IActionResult> Create(NewRepairRequest request, CancellationToken ct)
    {
        var code = await service.CreateAsync(request, ct);
        return CreatedAtAction(nameof(Detail), new { code }, new { code });
    }

    [HttpPost("{code}/assignments")]
    public async Task<IActionResult> Assign(string code, AssignRepairRequest request, CancellationToken ct)
    {
        await service.AssignAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/tasks/{taskId:guid}/attempts")]
    public async Task<IActionResult> Start(string code, Guid taskId, StartRepairAttempt request, CancellationToken ct)
        => Ok(new { orderCode = await service.StartAsync(code, taskId, request, ct) });

    [HttpPost("tasks/orders")]
    public async Task<IActionResult> StartSelectedTasks(CreateServiceOrderRequest request, CancellationToken ct)
        => Ok(new { orderCode = await service.StartSelectedTasksAsync(request, ct) });

    [HttpPost("tasks/drafts")]
    public async Task<IActionResult> CreateSelectedTaskDraft(CreateServiceOrderRequest request, CancellationToken ct)
        => Ok(new { orderCode = await service.StartSelectedTasksAsync(request, ct, saveDraft: true) });

    [HttpPost("{code}/close")]
    public async Task<IActionResult> Close(string code, CloseRepairRequest request, CancellationToken ct)
    {
        await service.CloseAsync(code, request, ct);
        return NoContent();
    }
}

using CSVC.UseCases.ProcurementRequests;
using Microsoft.AspNetCore.Mvc;

namespace CSVC.API.Controllers;

[Route("api/v1/procurement-requests")]
public sealed class ProcurementRequestsController(IProcurementRequestService service) : AuthenticatedApiControllerBase
{
    [HttpPost("documents/preview")]
    public async Task<IActionResult> PreviewDocument(ProcurementDocumentSelection input, CancellationToken ct)
        => Ok(await service.PreviewDocumentAsync(input, ct));
    [HttpPost("documents")]
    public async Task<IActionResult> CreateDocument(CreateProcurementDocument input, CancellationToken ct)
        => Ok(await service.CreateDocumentAsync(input, ct));
    [HttpGet("task-lines")]
    public async Task<IActionResult> TaskLines([FromQuery] ProcurementTaskLineQuery query, CancellationToken ct) => Ok(await service.TaskLinesAsync(query, ct));
    [HttpPut("{code}/stock-fulfillment")]
    public async Task<IActionResult> StockFulfillment(string code, SaveStockFulfillment input, CancellationToken ct)
    { await service.SaveStockFulfillmentAsync(code, input, ct); return NoContent(); }
    [HttpGet("{code}/stock-devices")]
    public async Task<IActionResult> StockDevices(string code, [FromQuery] string sourceLineCode, [FromQuery] ProcurementDeviceQuery query, CancellationToken ct)
        => Ok(await service.StockDevicesAsync(code, sourceLineCode, query, ct));
    [HttpGet("{code}/received-devices")]
    public async Task<IActionResult> ReceivedDevices(string code, CancellationToken ct) => Ok(await service.ReceivedDevicesAsync(code, ct));
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] ProcurementQuery query, CancellationToken ct) => Ok(await service.ListAsync(query, ct));
    [HttpGet("{code}")]
    public async Task<IActionResult> Get(string code, CancellationToken ct) => Ok(await service.GetAsync(code, ct));
    [HttpPost("{code}/split")]
    public async Task<IActionResult> Split(string code, SplitSourceRequest input, CancellationToken ct)
    { await service.SplitAsync(code, input, ct); return NoContent(); }
    [HttpGet("{code}/stock")]
    public async Task<IActionResult> Stock(string code, CancellationToken ct) => Ok(await service.StockAsync(code, ct));
    [HttpPost("{code}/catalogs")]
    public async Task<IActionResult> ResolveCatalogs(string code, ResolveRequestCatalogs input, CancellationToken ct)
        => Ok(new { version = await service.ResolveCatalogsAsync(code, input, ct) });
    [HttpPost("{code}/track-purchase")]
    public async Task<IActionResult> TrackPurchase(string code, TrackPurchaseRequest input, CancellationToken ct)
    { await service.TrackPurchaseAsync(code, input, ct); return NoContent(); }
    [HttpPost("{code}/receive")]
    public async Task<IActionResult> ReceivePurchase(string code, ReceivePurchaseRequest input, CancellationToken ct)
    { await service.ReceivePurchaseAsync(code, input, ct); return NoContent(); }
    [HttpGet("assignees")]
    public async Task<IActionResult> Assignees(CancellationToken ct) => Ok(await service.AssigneesAsync(ct));
    [HttpGet("task-assignees")]
    public async Task<IActionResult> TaskAssignees(CancellationToken ct) => Ok(await service.TaskAssigneesAsync(ct));
    [HttpGet("workload")]
    public async Task<IActionResult> Workload(CancellationToken ct) => Ok(await service.WorkloadAsync(ct));
    [HttpPost("{code}/assignment")]
    public async Task<IActionResult> Assign(string code, AssignSourceRequest input, CancellationToken ct)
    { await service.AssignAsync(code, input, ct); return NoContent(); }
    [HttpPost("{code}/start-repair")]
    public async Task<IActionResult> StartRepair(string code, StartSourceRepair input, CancellationToken ct)
        => Ok(await service.StartRepairAsync(code, input, ct));
    [HttpGet("{code}/history")]
    public async Task<IActionResult> History(string code, CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        => Ok(await service.HistoryAsync(code, page, pageSize, ct));
    [HttpPost("simulated-events")]
    public async Task<IActionResult> Simulate(PmmsSimulatedEvent input, CancellationToken ct) => Ok(await service.SimulateAsync(input, ct));
    [HttpPost("{code}/status")]
    public async Task<IActionResult> Status(string code, ProcurementTransition input, CancellationToken ct)
    { await service.TransitionAsync(code, input, ct); return NoContent(); }
    [HttpPost("{code}/review-source-update")]
    public async Task<IActionResult> Review(string code, ProcurementTransition input, CancellationToken ct)
    { await service.ReviewAsync(code, input, ct); return NoContent(); }
    [HttpPost("{code}/complete")]
    public async Task<IActionResult> Complete(string code, ProcurementClose input, CancellationToken ct)
    { await service.CompleteAsync(code, input, ct); return NoContent(); }
    [HttpPost("{code}/service-evidence")]
    public async Task<IActionResult> ServiceEvidence(string code, RecordServiceEvidence input, CancellationToken ct)
    { await service.RecordServicesAsync(code, input, ct); return NoContent(); }
    [HttpPost("{code}/accept-results")]
    public async Task<IActionResult> AcceptResults(string code, AcceptRequestResults input, CancellationToken ct)
    { await service.AcceptResultsAsync(code, input, ct); return NoContent(); }
}

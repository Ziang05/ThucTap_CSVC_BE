using CSVC.UseCases.Common;
using CSVC.UseCases.ServiceOrders;
using CSVC.UseCases.ServiceOrders.DTOs;
using Microsoft.AspNetCore.Mvc;

namespace CSVC.API.Controllers;

[Route("api/v1/service-orders")]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ServiceOrdersController(IServiceOrderService service) : AuthenticatedApiControllerBase
{
    [HttpGet]
    [ProducesResponseType<PagedResult<ServiceOrderDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<ServiceOrderDto>>> List([FromQuery] ServiceOrderListQuery query, CancellationToken ct)
        => Ok(await service.ListAsync(query, ct));

    [HttpGet("{code}")]
    [ProducesResponseType<ServiceOrderDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ServiceOrderDto>> Get(string code, CancellationToken ct)
        => Ok(await service.GetAsync(code, ct));

    [HttpPost]
    [ProducesResponseType<ServiceOrderDto>(StatusCodes.Status201Created)]
    public async Task<ActionResult<ServiceOrderDto>> Create(CreateServiceOrderRequest request, CancellationToken ct)
    {
        var order = await service.CreateAsync(request, ct);
        return CreatedAtAction(nameof(Get), new { code = order.DisplayCode }, order);
    }

    [HttpPut("{code}/draft")]
    public async Task<ActionResult<ServiceOrderDto>> EditDraft(string code, EditServiceOrderDraftRequest request, CancellationToken ct)
        => Ok(await service.EditDraftAsync(code, request, ct));

    [HttpPost("{code}/submit-draft")]
    public async Task<IActionResult> SubmitDraft(string code, ServiceTransitionRequest request, CancellationToken ct)
    {
        await service.SubmitDraftAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/withdraw")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Withdraw(string code, ServiceTransitionRequest request, CancellationToken ct)
    {
        await service.WithdrawForRevisionAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/return-for-revision")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ReturnForRevision(string code, ReturnServiceOrderRequest request, CancellationToken ct)
    {
        await service.ReturnForRevisionAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/approve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Approve(string code, ServiceTransitionRequest request, CancellationToken ct)
    {
        await service.ApproveAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/cancel")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Cancel(string code, CancelServiceOrderRequest request, CancellationToken ct)
    {
        await service.CancelAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/results")]
    [ProducesResponseType<ServiceOrderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Results(string code, RecordServiceResultsRequest request, CancellationToken ct,
        [FromQuery] bool includeOrder = false)
    {
        await service.RecordResultsAsync(code, request, ct);
        return includeOrder ? Ok(await service.GetAsync(code, ct)) : NoContent();
    }

    [HttpPost("{code}/reconcile-holds")]
    public async Task<IActionResult> Reconcile(string code, ServiceTransitionRequest request, CancellationToken ct)
        => Ok(new { released = await service.ReconcileHoldsAsync(code, request, ct) });

    [HttpGet("{code}/history")]
    [ProducesResponseType<PagedResult<ServiceHistoryDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<ServiceHistoryDto>>> History(string code, [FromQuery] ServiceHistoryQuery query, CancellationToken ct)
        => Ok(await service.HistoryAsync(code, query, ct));
}

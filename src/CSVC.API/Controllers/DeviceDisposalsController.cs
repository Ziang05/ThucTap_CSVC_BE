using CSVC.UseCases.Common;
using CSVC.UseCases.DeviceDisposals;
using Microsoft.AspNetCore.Mvc;

namespace CSVC.API.Controllers;

[Route("api/v1/device-disposals")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
public sealed class DeviceDisposalsController(IDeviceDisposalService disposals) : AuthenticatedApiControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PagedResult<DisposalSummary>>> List([FromQuery] DisposalListQuery query, CancellationToken ct)
        => Ok(await disposals.ListAsync(query, ct));

    [HttpGet("{code}")]
    public async Task<ActionResult<DisposalDetail>> Get(string code, CancellationToken ct)
        => Ok(await disposals.DetailAsync(code, ct));

    [HttpGet("{code}/history")]
    public async Task<ActionResult<PagedResult<DisposalEvent>>> History(string code, [FromQuery] DisposalPage query, CancellationToken ct)
        => Ok(await disposals.HistoryAsync(code, query, ct));

    [HttpGet("options/devices")]
    public async Task<ActionResult<PagedResult<DisposalDeviceOption>>> Options([FromQuery] DisposalOptionsQuery query, CancellationToken ct)
        => Ok(await disposals.OptionsAsync(query, ct));

    [HttpPost]
    [ProducesResponseType<DisposalDetail>(StatusCodes.Status201Created)]
    public async Task<ActionResult<DisposalDetail>> Create(CreateDisposalRequest request, CancellationToken ct)
    {
        var result = await disposals.CreateAsync(request, ct);
        return CreatedAtAction(nameof(Get), new { code = result.DisposalCode }, result);
    }

    [HttpPut("{code}/draft")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SaveDraft(string code, SaveDisposalDraftRequest request, CancellationToken ct)
    {
        await disposals.SaveDraftAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/cancel")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Cancel(string code, CancelDisposalRequest request, CancellationToken ct)
    {
        await disposals.CancelAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/submit-draft")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Submit(string code, VersionedDisposalRequest request, CancellationToken ct)
    {
        await disposals.SubmitAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/withdraw")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Withdraw(string code, VersionedDisposalRequest request, CancellationToken ct)
    {
        await disposals.WithdrawAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/return-for-revision")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Return(string code, ReviewDisposalRequest request, CancellationToken ct)
    {
        await disposals.ReturnAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/approve")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Approve(string code, ApproveDisposalRequest request, CancellationToken ct)
    {
        await disposals.ApproveAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/reject")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Reject(string code, ReviewDisposalRequest request, CancellationToken ct)
    {
        await disposals.RejectAsync(code, request, ct);
        return NoContent();
    }

    [HttpPost("{code}/results")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RecordResults(string code, RecordDisposalResultsRequest request, CancellationToken ct)
    {
        await disposals.RecordResultsAsync(code, request, ct);
        return NoContent();
    }
}

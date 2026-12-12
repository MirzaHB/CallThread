using MediatR;
using Microsoft.AspNetCore.Mvc;
using Shop.Application.Common;
using Shop.Application.Returns;

namespace Shop.Api.Controllers;

[ApiController]
[Route("api/returns")]
public sealed class ReturnsController(ISender sender) : ControllerBase
{
    [HttpPut("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, [FromHeader(Name = "x-requestid")] Guid requestId, CancellationToken ct)
    {
        var ok = await sender.Send(new IdentifiedCommand<ApproveReturnCommand, bool>(new ApproveReturnCommand(id), requestId), ct);
        return ok ? Ok() : NotFound();
    }

    [HttpPut("{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, [FromHeader(Name = "x-requestid")] Guid requestId, CancellationToken ct)
    {
        var ok = await sender.Send(new IdentifiedCommand<CancelReturnCommand, bool>(new CancelReturnCommand(id), requestId), ct);
        return ok ? Ok() : NotFound();
    }
}

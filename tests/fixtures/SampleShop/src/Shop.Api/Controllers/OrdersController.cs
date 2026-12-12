using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Shop.Application;
using Shop.Domain.Orders;

namespace Shop.Api.Controllers;

[ApiController]
[Route("api/orders")]
public sealed class OrdersController(IOrderService orders) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(OrderRequest request, CancellationToken ct)
    {
        var order = await orders.PlaceAsync(request, ct);
        return CreatedAtAction(nameof(Get), new { id = order.Id }, order);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var order = await orders.GetAsync(id, ct);
        return order is null ? NotFound() : Ok(order);
    }

    [Authorize]
    [HttpPost("{id:guid}/reorder")]
    public async Task<IActionResult> Reorder(Guid id, CancellationToken ct)
    {
        var existing = await orders.GetAsync(id, ct);
        if (existing is null) return NotFound();
        var copy = await orders.PlaceAsync(new OrderRequest(existing.CustomerId, existing.Lines, null), ct);
        return Ok(copy);
    }
}

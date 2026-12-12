using Microsoft.AspNetCore.Mvc;

namespace Orders.Api;

[ApiController]
[Route("api/items")]
public sealed class ItemsController : ControllerBase
{
    [HttpGet("{id}")]
    public IActionResult Get(int id) => Ok(id);

    [HttpGet("by")]
    public IActionResult GetBy(string x) => Ok(x);
}

using Microsoft.AspNetCore.Mvc;

namespace AblStatus.Api.Controllers;

/// <summary>Liveness / health endpoint.</summary>
[ApiController]
public class StatusController : ControllerBase
{
    [HttpGet("/healthz")]
    [ProducesResponseType(200)]
    public IActionResult Healthz() => Ok(new { status = "ok" });
}

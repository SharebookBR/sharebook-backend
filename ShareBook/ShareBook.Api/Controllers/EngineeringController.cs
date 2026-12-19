using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using ShareBook.Api.Engineering;
using ShareBook.Api.Filters;
using ShareBook.Service.Authorization;

namespace ShareBook.Api.Controllers;

[Route("api/engineering")]
[EnableCors("AllowAllHeaders")]
[Authorize("Bearer")]
[AuthorizationFilter(Permissions.Permission.ApproveBook)]
public sealed class EngineeringController(EngineeringTelemetry telemetry) : Controller
{
    [HttpGet("overview")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Overview([FromQuery] int hours = 24, CancellationToken ct = default)
    {
        if (hours is not (1 or 24 or 168))
            return BadRequest("Períodos disponíveis: 1 h, 24 h e 7 dias.");
        return Ok(await telemetry.ReadAsync(hours, ct));
    }

    [HttpGet("database/statements/{queryId}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DatabaseStatement(string queryId, CancellationToken ct = default)
    {
        var statement = await telemetry.ReadDatabaseStatementAsync(queryId, ct);
        return statement is null ? NotFound() : Ok(statement);
    }
}

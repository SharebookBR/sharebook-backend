using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ShareBook.Api.Filters;
using ShareBook.Service.Analytics;
using ShareBook.Service.Authorization;
using System.Threading.Tasks;

namespace ShareBook.Api.Controllers;

[Route("api/[controller]")]
public class AnalyticsController(IAnalyticsService analyticsService) : ControllerBase
{
    private readonly IAnalyticsService _analyticsService = analyticsService;

    [HttpGet("dashboard")]
    [Authorize("Bearer")]
    [AuthorizationFilter(Permissions.Permission.ApproveBook)]
    public async Task<IActionResult> GetDashboard([FromQuery] bool isoWeeks = false)
    {
        var dashboard = await _analyticsService.GetDashboardAsync(isoWeeks);
        return Ok(dashboard);
    }
}

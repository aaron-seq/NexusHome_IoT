using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.API.Controllers;

[Authorize(Policy = "UserAccess")]
[ApiController]
[Route("api/v1/[controller]")]
public class AlertsController(SmartHomeDbContext context, TimeProvider clock, ILogger<AlertsController> logger) : ControllerBase
{
    /// <summary>
    /// List alerts, newest first
    /// </summary>
    /// <param name="acknowledged">Only acknowledged (true) or only open alerts (false). Leave out for both.</param>
    /// <param name="pageNumber">Starts at 1</param>
    /// <param name="pageSize">1 to 100</param>
    /// <param name="cancellationToken">Stops the query when the client disconnects</param>
    [HttpGet]
    public async Task<ActionResult<AlertPageDto>> GetAlertsAsync(
        bool? acknowledged,
        [Range(1, 1_000_000)] int pageNumber = 1,
        [Range(1, 100)] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var alerts = context.DeviceAlerts.AsNoTracking()
            .Where(alert => acknowledged == null || alert.IsAcknowledged == acknowledged);

        var totalCount = await alerts.CountAsync(cancellationToken);
        var page = await alerts
            .Include(alert => alert.SmartHomeDevice)
            .OrderByDescending(alert => alert.CreatedAt).ThenByDescending(alert => alert.Id)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new AlertPageDto(
            page.ConvertAll(alert => AlertDto.From(alert, alert.SmartHomeDevice)), totalCount, pageNumber, pageSize);
    }

    /// <summary>
    /// Mark an alert as seen. Repeating it changes nothing.
    /// </summary>
    /// <response code="200">Returns the acknowledged alert</response>
    /// <response code="404">There is no such alert</response>
    [HttpPost("{id:int}/acknowledge")]
    public async Task<ActionResult<AlertDto>> AcknowledgeAsync(int id, CancellationToken cancellationToken)
    {
        var alert = await context.DeviceAlerts
            .Include(a => a.SmartHomeDevice)
            .SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (alert == null)
        {
            return NotFound();
        }

        if (!alert.IsAcknowledged)
        {
            alert.IsAcknowledged = true;
            alert.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            await context.SaveChangesAsync(cancellationToken);
            // The table has no column for who did it.
            logger.LogInformation("User {UserId} acknowledged alert {AlertId}", User.FindFirst("id")?.Value, id);
        }

        return AlertDto.From(alert, alert.SmartHomeDevice);
    }
}

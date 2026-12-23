using Microsoft.AspNetCore.SignalR;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.Core.Services;

/// <summary>Creates alerts about devices.</summary>
public sealed class DeviceAlerts(
    SmartHomeDbContext context,
    IHubContext<SystemNotificationHub> hub,
    TimeProvider clock,
    ILogger<DeviceAlerts> logger)
{
    /// <summary>
    /// Saves an alert for a stored device, then sends it to the signed-in clients on <c>/hubs/notifications</c>.
    /// </summary>
    public async Task RaiseAsync(
        SmartHomeDevice device, string type, AlertSeverity severity, string message, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var alert = new DeviceAlert
        {
            SmartHomeDeviceId = device.Id,
            AlertType = type,
            Severity = severity.ToString(),
            Message = message,
            CreatedAt = now,
            UpdatedAt = now
        };
        context.DeviceAlerts.Add(alert);
        await context.SaveChangesAsync(cancellationToken);

        try
        {
            await hub.Clients.All.SendAsync("ReceiveDeviceAlert", AlertDto.From(alert, device), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // It is saved, so clients see it the next time they load the list.
            logger.LogWarning(ex, "Alert {AlertId} was saved but not sent to connected clients", alert.Id);
        }
    }
}

using Microsoft.AspNetCore.SignalR;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.Core.Services;

public enum AlertSeverity
{
    Information,
    Warning,
    Error,
    Critical
}

/// <summary>Creates alerts about devices.</summary>
public sealed class DeviceAlerts(
    SmartHomeDbContext context,
    IHubContext<SystemNotificationHub> hub,
    ILogger<DeviceAlerts> logger)
{
    /// <summary>
    /// Saves an alert for a stored device, then sends it to the signed-in clients on <c>/hubs/notifications</c>.
    /// </summary>
    /// <remarks>
    /// <paramref name="createdAt"/> is the UTC time at which the caller looked at the device, not the time of saving:
    /// whatever the device reports in between is newer than the alert.
    /// </remarks>
    public async Task RaiseAsync(
        SmartHomeDevice device, string type, AlertSeverity severity, string message, DateTime createdAt,
        CancellationToken cancellationToken)
    {
        var alert = new DeviceAlert
        {
            SmartHomeDeviceId = device.Id,
            AlertType = type,
            Severity = severity.ToString(),
            Message = message,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
        context.DeviceAlerts.Add(alert);
        await context.SaveChangesAsync(cancellationToken);

        try
        {
            await hub.Clients.All.SendAsync("ReceiveDeviceAlert", AlertDto.From(alert, device), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // It is saved, so clients see it the next time they load the list.
            logger.LogWarning(ex, "Alert {AlertId} was saved but not sent to connected clients", alert.Id);
        }
    }
}

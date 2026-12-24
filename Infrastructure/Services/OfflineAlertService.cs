using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.Infrastructure.Services;

/// <summary>
/// Raises an alert when a device that used to report has gone quiet.
/// </summary>
/// <remarks>
/// An outage starts at the device's last report, so an alert that is newer than the last report
/// belongs to the current outage. That survives restarts without storing anything else.
/// ponytail: two API instances on one database could both raise the same alert. Add a unique key if that is ever supported.
/// </remarks>
public sealed class OfflineAlertService(
    IServiceScopeFactory scopes,
    DeviceConnectivity connectivity,
    TimeProvider clock,
    ILogger<OfflineAlertService> logger) : BackgroundService
{
    private const string AlertType = "DeviceOffline";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>One failed check is fine. After more, reports may have been lost.</summary>
    private static readonly TimeSpan LongestGap = 3 * Interval;

    /// <summary>
    /// While an alert waits to be acknowledged, further outages of that device add at most one a day.
    /// An outage that began longer than this before the API last ran is old news.
    /// </summary>
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);

    private DateTime _lastCheck;
    private DateTime _hearingSince;
    private DateTime? _oldestOutage;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var startedAt = clock.GetUtcNow().UtcDateTime;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RaiseAlertsAsync(startedAt, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Looking for devices that went offline failed");
            }

            await Task.Delay(Interval, clock, stoppingToken);
        }
    }

    private async Task RaiseAlertsAsync(DateTime startedAt, CancellationToken cancellationToken)
    {
        // Read the time before the devices: a report that arrives during the check is then newer than the alert.
        var now = clock.GetUtcNow().UtcDateTime;
        var lastAllowedReport = now - connectivity.MaxSilence;
        var aDayAgo = now - OneDay;
        using var scope = scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        var alerts = scope.ServiceProvider.GetRequiredService<DeviceAlerts>();

        // The newest report from before the start shows when the API last ran.
        var oldestOutage = _oldestOutage ??= (await context.SmartDevices
            .Where(device => device.IsCurrentlyOnline && device.LastCommunicationTime <= startedAt)
            .MaxAsync(device => (DateTime?)device.LastCommunicationTime, cancellationToken) ?? startedAt) - OneDay;

        var quietDevices = await context.SmartDevices.AsNoTracking()
            // The stored IsCurrentlyOnline means that the device has reported at some point.
            .Where(device => device.IsActive && device.IsCurrentlyOnline
                && device.LastCommunicationTime < lastAllowedReport
                && device.LastCommunicationTime >= oldestOutage)
            .Where(device => !device.GeneratedAlerts.Any(alert => alert.AlertType == AlertType
                && (alert.CreatedAt > device.LastCommunicationTime
                    || (!alert.IsAcknowledged && alert.CreatedAt > aDayAgo))))
            .OrderBy(device => device.Id)
            .ToListAsync(cancellationToken);

        if ((now - _lastCheck).Duration() > LongestGap)
        {
            // The API just started, the host slept, the clock was changed or the database was away.
            // Devices could not report meanwhile, so they get the full time again.
            _hearingSince = now;
        }

        _lastCheck = now;
        if (lastAllowedReport < _hearingSince)
        {
            return;
        }

        foreach (var device in quietDevices)
        {
            var message = string.Create(CultureInfo.InvariantCulture,
                $"{device.DeviceFriendlyName} has not reported since {device.LastCommunicationTime:yyyy-MM-dd HH:mm} UTC.");
            await alerts.RaiseAsync(device, AlertType, AlertSeverity.Warning, message, now, cancellationToken);
        }
    }
}

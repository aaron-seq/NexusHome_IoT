using System.Threading;
using System.Threading.Tasks;

namespace NexusHome.IoT.Core.Services.Interfaces;

/// <summary>
/// Sends real-time notifications to connected web clients
/// </summary>
public interface INotificationDispatcher
{
    /// <summary>
    /// Broadcasts real-time notification to all connected web clients via SignalR
    /// </summary>
    /// <param name="notificationMessage">Broadcast message content</param>
    /// <param name="notificationType">Classification of notification (alert, info, success, warning, error)</param>
    /// <param name="targetUserGroups">Optional user groups to target (null = broadcast to all)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task BroadcastRealTimeNotificationAsync(string notificationMessage, string notificationType,
                                          IEnumerable<string>? targetUserGroups = null,
                                          CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends energy consumption threshold alert with consumption data
    /// </summary>
    /// <param name="currentPowerUsageWatts">Current power consumption in watts</param>
    /// <param name="thresholdWatts">Configured threshold that was exceeded</param>
    /// <param name="estimatedMonthlyCost">Projected monthly cost based on current usage</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task SendEnergyThresholdAlertAsync(decimal currentPowerUsageWatts, decimal thresholdWatts,
                                     decimal estimatedMonthlyCost,
                                     CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends maintenance reminder notification for scheduled device maintenance
    /// </summary>
    /// <param name="deviceIdentifier">Device requiring maintenance</param>
    /// <param name="maintenanceType">Type of maintenance required</param>
    /// <param name="scheduledMaintenanceDate">When maintenance is scheduled</param>
    /// <param name="estimatedDurationHours">Expected maintenance duration</param>
    /// <param name="technicianContactInfo">Contact information for assigned technician</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task SendMaintenanceReminderAsync(string deviceIdentifier, string maintenanceType,
                                     DateTime scheduledMaintenanceDate, int estimatedDurationHours,
                                     string? technicianContactInfo,
                                     CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets notification delivery statistics for monitoring and analytics
    /// </summary>
    /// <param name="startDateRange">Statistics start date</param>
    /// <param name="endDateRange">Statistics end date</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Notification delivery statistics grouped by channel and status</returns>
    Task<NotificationStatistics> GetNotificationStatisticsAsync(DateTime startDateRange, DateTime endDateRange,
                                                               CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents alert severity levels for device and system notifications
/// </summary>
public enum AlertSeverity
{
    /// <summary>
    /// Informational message requiring no action
    /// </summary>
    Information = 0,

    /// <summary>
    /// Warning about potential issues requiring attention
    /// </summary>
    Warning = 1,

    /// <summary>
    /// Error condition requiring corrective action
    /// </summary>
    Error = 2,

    /// <summary>
    /// Critical system failure requiring immediate intervention
    /// </summary>
    Critical = 3
}

/// <summary>
/// Contains notification delivery statistics for monitoring and performance analysis
/// </summary>
public class NotificationStatistics
{
    /// <summary>
    /// Total number of notifications sent across all channels
    /// </summary>
    public int TotalNotificationsSent { get; set; }

    /// <summary>
    /// Number of successfully delivered notifications
    /// </summary>
    public int SuccessfulDeliveries { get; set; }

    /// <summary>
    /// Number of failed notification deliveries
    /// </summary>
    public int FailedDeliveries { get; set; }

    /// <summary>
    /// Average delivery time in milliseconds
    /// </summary>
    public double AverageDeliveryTimeMilliseconds { get; set; }

    /// <summary>
    /// Delivery statistics broken down by notification channel
    /// </summary>
    public Dictionary<string, ChannelStatistics> ChannelStatistics { get; set; } = new();

    /// <summary>
    /// Time period these statistics cover
    /// </summary>
    public TimeSpan StatisticsPeriod { get; set; }
}

/// <summary>
/// Contains delivery statistics for a specific notification channel
/// </summary>
public class ChannelStatistics
{
    /// <summary>
    /// Channel name (Email, SMS, Push, RealTime)
    /// </summary>
    public string ChannelName { get; set; } = string.Empty;

    /// <summary>
    /// Number of notifications sent through this channel
    /// </summary>
    public int NotificationCount { get; set; }

    /// <summary>
    /// Number of successful deliveries for this channel
    /// </summary>
    public int SuccessfulCount { get; set; }

    /// <summary>
    /// Number of failed deliveries for this channel
    /// </summary>
    public int FailedCount { get; set; }

    /// <summary>
    /// Average delivery time for this channel in milliseconds
    /// </summary>
    public double AverageDeliveryTimeMilliseconds { get; set; }
}

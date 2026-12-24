using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.SignalR;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Application.Hubs;

namespace NexusHome.IoT.Core.Services;

public class NotificationDispatcher : INotificationDispatcher
{
    private readonly ILogger<NotificationDispatcher> _logger;
    private readonly IHubContext<SystemNotificationHub> _hubContext;

    public NotificationDispatcher(
        ILogger<NotificationDispatcher> logger,
        IHubContext<SystemNotificationHub> hubContext)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hubContext = hubContext ?? throw new ArgumentNullException(nameof(hubContext));
    }

    public async Task BroadcastRealTimeNotificationAsync(
        string notificationMessage, 
        string notificationType,
        IEnumerable<string>? targetUserGroups = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Broadcasting real-time {Type} notification: {Message}", notificationType, notificationMessage);
        
        try
        {
            var payload = new
            {
                Type = notificationType,
                Message = notificationMessage,
                Timestamp = DateTime.UtcNow
            };

            if (targetUserGroups == null || !targetUserGroups.Any())
            {
                await _hubContext.Clients.All.SendAsync("ReceiveNotification", payload, cancellationToken);
            }
            else
            {
                foreach (var group in targetUserGroups)
                {
                    await _hubContext.Clients.Group(group).SendAsync("ReceiveNotification", payload, cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error broadcasting real-time notification");
        }
    }

    public async Task SendEnergyThresholdAlertAsync(
        decimal currentPowerUsageWatts, 
        decimal thresholdWatts,
        decimal estimatedMonthlyCost, 
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Energy threshold exceeded: {Current}W > {Threshold}W, Est. Monthly Cost: ${Cost}", 
            currentPowerUsageWatts, thresholdWatts, estimatedMonthlyCost);
        
        try
        {
            var payload = new
            {
                Type = "EnergyThresholdAlert",
                CurrentUsageWatts = currentPowerUsageWatts,
                ThresholdWatts = thresholdWatts,
                ExceededBy = currentPowerUsageWatts - thresholdWatts,
                EstimatedMonthlyCost = estimatedMonthlyCost,
                Timestamp = DateTime.UtcNow
            };

            await _hubContext.Clients.All.SendAsync("ReceiveEnergyAlert", payload, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending energy threshold alert");
        }
    }

    public async Task SendMaintenanceReminderAsync(
        string deviceIdentifier, 
        string maintenanceType,
        DateTime scheduledMaintenanceDate, 
        int estimatedDurationHours,
        string? technicianContactInfo, 
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Sending maintenance reminder for {DeviceId}: {MaintenanceType} on {Date}", 
            deviceIdentifier, maintenanceType, scheduledMaintenanceDate);
        
        try
        {
            var payload = new
            {
                Type = "MaintenanceReminder",
                DeviceId = deviceIdentifier,
                MaintenanceType = maintenanceType,
                ScheduledDate = scheduledMaintenanceDate,
                EstimatedDurationHours = estimatedDurationHours,
                TechnicianContact = technicianContactInfo,
                Timestamp = DateTime.UtcNow
            };

            await _hubContext.Clients.All.SendAsync("ReceiveMaintenanceReminder", payload, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending maintenance reminder");
        }
    }

    public async Task<NotificationStatistics> GetNotificationStatisticsAsync(
        DateTime startDateRange, 
        DateTime endDateRange,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Getting notification statistics from {Start} to {End}", startDateRange, endDateRange);
        
        // TODO: Retrieve actual statistics from notification tracking database
        // For now, return mock statistics
        await Task.CompletedTask;

        return new NotificationStatistics
        {
            TotalNotificationsSent = 1250,
            SuccessfulDeliveries = 1200,
            FailedDeliveries = 50,
            AverageDeliveryTimeMilliseconds = 150.5,
            StatisticsPeriod = endDateRange - startDateRange,
            ChannelStatistics = new Dictionary<string, ChannelStatistics>
            {
                ["Email"] = new ChannelStatistics
                {
                    ChannelName = "Email",
                    NotificationCount = 400,
                    SuccessfulCount = 385,
                    FailedCount = 15,
                    AverageDeliveryTimeMilliseconds = 250.0
                },
                ["SMS"] = new ChannelStatistics
                {
                    ChannelName = "SMS",
                    NotificationCount = 150,
                    SuccessfulCount = 145,
                    FailedCount = 5,
                    AverageDeliveryTimeMilliseconds = 100.0
                },
                ["Push"] = new ChannelStatistics
                {
                    ChannelName = "Push",
                    NotificationCount = 350,
                    SuccessfulCount = 330,
                    FailedCount = 20,
                    AverageDeliveryTimeMilliseconds = 75.0
                },
                ["RealTime"] = new ChannelStatistics
                {
                    ChannelName = "RealTime",
                    NotificationCount = 350,
                    SuccessfulCount = 340,
                    FailedCount = 10,
                    AverageDeliveryTimeMilliseconds = 25.0
                }
            }
        };
    }
}

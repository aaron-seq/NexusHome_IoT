using NexusHome.IoT.Core.DTOs;
using NexusHome.IoT.Core.Services.Interfaces;

namespace NexusHome.IoT.Core.Services;

/// <summary>
/// Simulates predictions: the failure probability is a random number. No device
/// data or trained model is involved.
/// </summary>
public class PredictiveMaintenanceService : IPredictiveMaintenanceService
{
    private readonly ILogger<PredictiveMaintenanceService> _logger;

    public PredictiveMaintenanceService(ILogger<PredictiveMaintenanceService> logger)
    {
        _logger = logger;
    }

    public Task<MaintenancePrediction> PredictMaintenanceNeedAsync(int deviceId)
    {
        _logger.LogInformation("Simulating a maintenance prediction for device {DeviceId}", deviceId);

        return Task.FromResult(new MaintenancePrediction
        {
            DeviceId = deviceId,
            FailureProbability = Random.Shared.NextDouble()
        });
    }
}

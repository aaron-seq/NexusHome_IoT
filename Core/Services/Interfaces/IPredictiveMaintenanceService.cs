using NexusHome.IoT.Core.DTOs;

namespace NexusHome.IoT.Core.Services.Interfaces;

public interface IPredictiveMaintenanceService
{
    Task<MaintenancePrediction> PredictMaintenanceNeedAsync(int deviceId);
}

using NexusHome.IoT.Core.DTOs;

namespace NexusHome.IoT.Core.Services.Interfaces;

public interface IEnergyOptimizationService
{
    Task<OptimizationResult> OptimizeEnergyUsageAsync(DateTime startTime, DateTime endTime);
    Task ExecuteOptimizationPlanAsync(OptimizationPlan plan);
}

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Core.DTOs;
using NexusHome.IoT.Infrastructure.Configuration;

namespace NexusHome.IoT.Core.Services;

public class EnergyOptimizationBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<EnergyOptimizationBackgroundService> _logger;
    private readonly EnergyOptimizationSettings _settings;
    private readonly TimeProvider _timeProvider;

    public EnergyOptimizationBackgroundService(
        IServiceProvider serviceProvider,
        ILogger<EnergyOptimizationBackgroundService> logger,
        IOptions<EnergyOptimizationSettings> settings,
        TimeProvider timeProvider)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _settings = settings.Value;
        _timeProvider = timeProvider;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.EnableAutomaticOptimization)
        {
            _logger.LogInformation("Energy Optimization Service is disabled by EnergyOptimization:EnableAutomaticOptimization");
            return;
        }

        var interval = TimeSpan.FromMinutes(_settings.OptimizationIntervalMinutes);
        using var timer = new PeriodicTimer(interval, _timeProvider);

        _logger.LogInformation("Energy Optimization Service started with interval: {Interval}", interval);

        do
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var optimizationService = scope.ServiceProvider.GetRequiredService<IEnergyOptimizationService>();

                // Run optimization every interval
                var startTime = DateTime.UtcNow;
                var endTime = startTime.AddHours(24);

                var result = await optimizationService.OptimizeEnergyUsageAsync(startTime, endTime);

                _logger.LogInformation("Energy optimization completed. Potential savings: {Savings:C}", 
                    result.EstimatedCostSavings);

                // Execute high-priority optimization strategies automatically
                var autoExecuteStrategies = result.Strategies
                    .Where(s => s.AutoExecute && s.ComfortImpact < 2.0)
                    .Take(3)
                    .ToList();

                foreach (var strategy in autoExecuteStrategies)
                {
                    try
                    {
                        var plan = ConvertStrategyToPlan(strategy);
                        await optimizationService.ExecuteOptimizationPlanAsync(plan);
                        _logger.LogInformation("Auto-executed optimization strategy: {StrategyName}", strategy.Name);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error auto-executing optimization strategy: {StrategyName}", strategy.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in energy optimization background service");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private OptimizationPlan ConvertStrategyToPlan(OptimizationStrategy strategy)
    {
        return new OptimizationPlan
        {
            Name = strategy.Name,
            Actions = new List<OptimizationAction>
            {
                new OptimizationAction
                {
                    ActionId = Guid.NewGuid().ToString(),
                    ActionType = OptimizationActionType.DeviceControl, // Defaulting
                    DeviceId = strategy.TargetDeviceId,
                    Parameters = strategy.Parameters,
                    ExecutionOrder = 1,
                    ExecutionStatus = OptimizationActionStatus.Pending
                }
            },
            ExecutionStatus = OptimizationPlanStatus.Pending,
            ExecutedAt = null
        };
    }
}

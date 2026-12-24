using System.ComponentModel.DataAnnotations;

namespace NexusHome.IoT.Infrastructure.Configuration;

/// <summary>Settings for the scheduled energy optimization worker.</summary>
public class EnergyOptimizationSettings
{
    /// <summary>
    /// Whether the worker runs. When false it neither analyses energy use nor executes strategies.
    /// </summary>
    public bool EnableAutomaticOptimization { get; set; } = true;

    /// <summary>Minutes between passes. The first pass runs at startup.</summary>
    [Range(1, 1440, ErrorMessage = "EnergyOptimization:OptimizationIntervalMinutes must be between {1} and {2} minutes.")]
    public int OptimizationIntervalMinutes { get; set; } = 5;
}

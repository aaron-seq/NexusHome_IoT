using NexusHome.IoT.Core.Domain;

namespace NexusHome.IoT.Core.DTOs;

public class OptimizationResult
{
    public DateTime OptimizationTimestamp { get; set; }
    public DateRange OptimizationPeriod { get; set; } = new();
    public decimal CurrentConsumption { get; set; }
    public List<OptimizationStrategy> Strategies { get; set; } = new();
    public decimal TotalPotentialSavings { get; set; }
    public decimal EstimatedCostSavings { get; set; }
    public decimal ComfortScore { get; set; }
    public decimal EnvironmentalImpact { get; set; }
    public List<string> RecommendedActions { get; set; } = new();
    public List<OptimizationStrategy> ImplementationPriority { get; set; } = new();
}

public class OptimizationStrategy
{
    public string Name { get; set; } = string.Empty;
    public OptimizationRuleType Type { get; set; }
    public string Description { get; set; } = string.Empty;
    public decimal PotentialSavings { get; set; }
    public double ComfortImpact { get; set; } // 0-10 scale
    public double ImplementationComplexity { get; set; } // 0-10 scale
    public bool AutoExecute { get; set; }
    public int? TargetDeviceId { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();
}

public class DateRange
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
}

public class OptimizationPlan
{
    public string Name { get; set; } = string.Empty;
    public List<OptimizationAction> Actions { get; set; } = new();
    public OptimizationPlanStatus ExecutionStatus { get; set; }
    public DateTime? ExecutedAt { get; set; }
}

public class OptimizationAction
{
    public string ActionId { get; set; } = string.Empty;
    public OptimizationActionType ActionType { get; set; }
    public int? DeviceId { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();
    public int ExecutionOrder { get; set; }
    public OptimizationActionStatus ExecutionStatus { get; set; }
    public DateTime? ExecutionTimestamp { get; set; }
    public string? ErrorMessage { get; set; }
}

public enum OptimizationActionType
{
    DeviceControl,
    ScheduleChange,
    BatteryOperation,
    LoadShifting,
    ThermalAdjustment
}

public enum OptimizationActionStatus
{
    Pending,
    InProgress,
    Completed,
    Failed,
    Cancelled
}

public enum OptimizationPlanStatus
{
    Pending,
    InProgress,
    Completed,
    PartiallyCompleted,
    Failed,
    Cancelled
}

public class SolarGenerationForecast
{
    public DateTime Timestamp { get; set; }
    public decimal PredictedGeneration { get; set; }
    public double Confidence { get; set; }
    public string WeatherConditions { get; set; } = string.Empty;
}

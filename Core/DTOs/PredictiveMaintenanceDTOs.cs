using NexusHome.IoT.Core.Domain;

namespace NexusHome.IoT.Core.DTOs;

public class MaintenancePredictionResult
{
    public int DeviceId { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public double FailureProbability { get; set; }
    public double Confidence { get; set; }
    public string Recommendation { get; set; } = string.Empty;
}

public class HealthScoreResult
{
    public int DeviceId { get; set; }
    public int HealthScore { get; set; }
}

public class MaintenancePrediction
{
    public int DeviceId { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public DeviceCategory DeviceType { get; set; }
    public double FailureProbability { get; set; }
    public DateTime? PredictedFailureDate { get; set; }
    public double Confidence { get; set; }
    public List<string> RecommendedActions { get; set; } = new();
    public Dictionary<string, float> FeatureImportance { get; set; } = new();
    public DateTime LastUpdated { get; set; }
}

public class AnomalyDetectionResult
{
    public int DeviceId { get; set; }
    public bool HasAnomalies { get; set; }
    public int AnomalyCount { get; set; }
    public List<AnomalyPoint> Anomalies { get; set; } = new();
    public double Confidence { get; set; }
    public DateTime DetectionTimestamp { get; set; }
}

public class AnomalyPoint
{
    public int Index { get; set; }
    public decimal Value { get; set; }
    public DateTime Timestamp { get; set; }
    public double Score { get; set; }
}

public class TimeSeriesData
{
    public DateTime Timestamp { get; set; }
    public float Value { get; set; }
}

namespace NexusHome.IoT.Core.DTOs;

public class MaintenancePrediction
{
    public int DeviceId { get; set; }

    /// <summary>From 0 to 1.</summary>
    public double FailureProbability { get; set; }
}

using System.ComponentModel.DataAnnotations;

namespace NexusHome.IoT.Application.DTOs;

/// <summary>
/// Data transfer object for smart home device information
/// </summary>
public class DeviceDto
{
    public int Id { get; set; }
    
    [Required]
    public string DeviceId { get; set; } = string.Empty;
    
    [Required]
    public string Name { get; set; } = string.Empty;
    
    [Required]
    public string Type { get; set; } = string.Empty;
    
    public string? Location { get; set; }
    
    public bool IsOnline { get; set; }
    
    /// <summary>
    /// Whether the device was last told to be on. Deleted devices are not returned at all.
    /// </summary>
    public bool IsActive { get; set; }
    
    public decimal PowerConsumption { get; set; }
    
    public string? Manufacturer { get; set; }
    
    public string? Model { get; set; }
    
    public string? FirmwareVersion { get; set; }
    
    /// <summary>
    /// When the device last reported. Missing until its first report.
    /// </summary>
    public DateTime? LastSeen { get; set; }
}

/// <summary>
/// Request for submitting device telemetry data
/// </summary>
public class DeviceTelemetryRequest
{
    [Required]
    public string DeviceId { get; set; } = string.Empty;
    
    /// <summary>
    /// Power in watts right now. Shown as the current power; it records no energy.
    /// </summary>
    [Range(0, TelemetryInterval.MaxWatts)]
    public decimal? PowerConsumption { get; set; }
    
    /// <summary>
    /// A measured period, which records energy and cost
    /// </summary>
    public TelemetryInterval? Interval { get; set; }
    
    // What the database columns can hold.
    [Range(-999_999.9999, 999_999.9999)]
    public decimal? Voltage { get; set; }
    
    [Range(-999_999.9999, 999_999.9999)]
    public decimal? Current { get; set; }
    
    [Range(-999_999.99, 999_999.99)]
    public decimal? Frequency { get; set; }
    
    [Range(-9_999.9999, 9_999.9999)]
    public decimal? PowerFactor { get; set; }
    
    public Dictionary<string, object>? AdditionalData { get; set; }
}

/// <summary>
/// Average power over a measured period of at most a day
/// </summary>
public class TelemetryInterval : IValidatableObject
{
    public const double MaxWatts = 100_000;
    public static readonly TimeSpan MaxLength = TimeSpan.FromDays(1);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(5);
    
    /// <summary>
    /// Start of the period, ending in Z or a UTC offset
    /// </summary>
    [Required]
    public DateTime? Start { get; set; }
    
    /// <summary>
    /// End of the period, ending in Z or a UTC offset
    /// </summary>
    [Required]
    public DateTime? End { get; set; }
    
    /// <summary>
    /// Average power in watts during the period
    /// </summary>
    [Required]
    [Range(0, MaxWatts)]
    public decimal? AverageWatts { get; set; }
    
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Start is not { } start || End is not { } end)
        {
            yield break;
        }
        
        if (start.Kind == DateTimeKind.Unspecified || end.Kind == DateTimeKind.Unspecified)
        {
            yield return new ValidationResult("Start and end must end in Z or a UTC offset.", [nameof(Start), nameof(End)]);
            yield break;
        }
        
        var length = end.ToUniversalTime() - start.ToUniversalTime();
        if (length <= TimeSpan.Zero)
        {
            yield return new ValidationResult("End must be after start.", [nameof(End)]);
        }
        else if (length > MaxLength)
        {
            yield return new ValidationResult("An interval can be at most 24 hours long.", [nameof(End)]);
        }
        
        var clock = (TimeProvider?)validationContext.GetService(typeof(TimeProvider)) ?? TimeProvider.System;
        if (end.ToUniversalTime() > clock.GetUtcNow().UtcDateTime + ClockTolerance)
        {
            yield return new ValidationResult("End is in the future.", [nameof(End)]);
        }
    }
}

/// <summary>
/// Energy consumption data point
/// </summary>
public class EnergyConsumptionDto
{
    /// <summary>
    /// UTC start of the measured period
    /// </summary>
    public DateTime Timestamp { get; set; }
    
    /// <summary>
    /// UTC end of the measured period; missing for a legacy reading
    /// </summary>
    public DateTime? IntervalEnd { get; set; }
    
    /// <summary>
    /// Stored before readings had a period, as if the power had lasted an hour. The energy
    /// and cost are usually too high and have not been corrected.
    /// </summary>
    public bool IsLegacy { get; set; }
    
    public decimal PowerConsumptionKwh { get; set; }
    
    public decimal Voltage { get; set; }
    
    public decimal Current { get; set; }
    
    public decimal Frequency { get; set; }
    
    public decimal PowerFactor { get; set; }
    
    public decimal CostEstimate { get; set; }
}

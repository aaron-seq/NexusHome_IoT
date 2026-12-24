using System.ComponentModel.DataAnnotations;

namespace NexusHome.IoT.Infrastructure.Configuration;

/// <summary>
/// When old energy readings are combined into hourly ones (docs/adr/ADR-004-energy-retention.md)
/// </summary>
public class EnergyRetentionSettings
{
    /// <summary>
    /// Days that a reading stays as it was sent. Without a value every reading stays.
    /// </summary>
    // Device history shows the last seven days unless asked for others.
    [Range(7, 3650)]
    public int? RawReadingDays { get; set; }

    /// <summary>
    /// Only logs how many readings would be deleted
    /// </summary>
    public bool DryRun { get; set; } = true;
}

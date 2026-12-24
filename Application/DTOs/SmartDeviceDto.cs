using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace NexusHome.IoT.Application.DTOs;

/// <summary>
/// One page of a longer list
/// </summary>
public record PagedResponse<T>(IReadOnlyList<T> Items, int TotalCount, int PageNumber, int PageSize)
{
    public int TotalPages => (TotalCount + PageSize - 1) / PageSize;
    public bool HasPreviousPage => PageNumber > 1;
    public bool HasNextPage => PageNumber < TotalPages;
}

/// <summary>
/// What a PUT replaces. Clients may send back everything they read; the other fields are ignored.
/// </summary>
public class DeviceUpdateRequestDto
{
    /// <summary>
    /// Must be the device in the URL. It cannot be changed.
    /// </summary>
    [Required]
    public string UniqueDeviceIdentifier { get; set; } = string.Empty;

    [Required]
    [StringLength(200)]
    public string DeviceFriendlyName { get; set; } = string.Empty;

    [StringLength(1000)]
    public string? DeviceDescription { get; set; }

    [StringLength(200)]
    public string? PhysicalLocation { get; set; }

    [StringLength(100)]
    public string? RoomAssignment { get; set; }

    public decimal? MaximumPowerRating { get; set; }

    /// <summary>
    /// Another name of <see cref="MaximumPowerRating"/>. If both are sent, the one that differs from the stored value counts.
    /// </summary>
    public decimal? MaximumPowerRatingWatts { get; set; }

    public string? DeviceConfigurationJson { get; set; }

    public string? AdditionalMetadataJson { get; set; }
}

/// <summary>
/// A command for one device, sent at once. Unknown fields are refused, so that nobody
/// takes a schedule or an option for granted that the API would ignore.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class DeviceCommandRequestDto
{
    /// <summary>
    /// Optional. If given, it must be the device in the URL.
    /// </summary>
    public string? DeviceIdentifier { get; set; }

    /// <summary>
    /// Command that the device understands, for example power_on or set_temperature
    /// </summary>
    [Required]
    [StringLength(50)]
    public string CommandType { get; set; } = string.Empty;

    /// <summary>
    /// Command-specific parameters
    /// </summary>
    [MaxLength(50)]
    public Dictionary<string, object>? CommandParameters { get; set; }

    /// <summary>
    /// low, normal, high or critical. Passed on to the device.
    /// </summary>
    [AllowedValues("low", "normal", "high", "critical")]
    public string PriorityLevel { get; set; } = "normal";

    /// <summary>
    /// How long the command stays valid. Passed on to the device; the API does not wait.
    /// </summary>
    [Range(1, 300)]
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Whether the device should confirm the command. Passed on to the device; the API does not wait.
    /// </summary>
    public bool RequireConfirmation { get; set; } = true;
}

using System.Text.Json.Serialization;
using NexusHome.IoT.Core.Domain;

namespace NexusHome.IoT.Application.DTOs;

/// <summary>
/// An alert about a device. All times are UTC. The acknowledged time is absent until someone acknowledges it.
/// </summary>
public sealed record AlertDto(
    int Id,
    string DeviceId,
    string DeviceName,
    string Type,
    string Severity,
    string Message,
    DateTime CreatedAt,
    bool IsAcknowledged,
    // The hub writes nulls and the controllers do not; clients get the same alert from both.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? AcknowledgedAt)
{
    public static AlertDto From(DeviceAlert alert, SmartHomeDevice device) => new(
        alert.Id,
        device.UniqueDeviceIdentifier,
        device.DeviceFriendlyName,
        alert.AlertType,
        alert.Severity,
        alert.Message,
        Utc(alert.CreatedAt),
        alert.IsAcknowledged,
        // Nothing changes an alert except acknowledging it.
        alert.IsAcknowledged ? Utc(alert.UpdatedAt) : null);

    // Databases return times without a kind, and JSON would then leave out the "Z".
    private static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);
}

/// <summary>
/// One page of alerts, newest first. The total counts the alerts that match the filter on all pages.
/// </summary>
public sealed record AlertPageDto(IReadOnlyList<AlertDto> Items, int TotalCount, int PageNumber, int PageSize);

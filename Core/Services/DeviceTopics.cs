namespace NexusHome.IoT.Core.Services;

/// <summary>
/// The only MQTT topics of the platform: <c>nexushome/devices/{id}/{telemetry|status|cmd}</c>.
/// Devices publish telemetry and status, the API publishes cmd, and neither writes to a topic it reads.
/// </summary>
public static class DeviceTopics
{
    private const string Devices = "nexushome/devices/";

    public const string AllTelemetry = Devices + "+/telemetry";
    public const string AllStatus = Devices + "+/status";

    /// <exception cref="ArgumentException">
    /// The identifier would name another topic. New identifiers cannot, but some old ones contain a slash.
    /// </exception>
    public static string Command(string deviceId) =>
        deviceId.IndexOfAny(['/', '+', '#']) < 0
            ? $"{Devices}{deviceId}/cmd"
            : throw new ArgumentException("An identifier with /, + or # cannot be used over MQTT.", nameof(deviceId));
}

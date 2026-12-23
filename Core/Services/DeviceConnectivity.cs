using NexusHome.IoT.Core.Domain;

namespace NexusHome.IoT.Core.Services;

/// <summary>
/// Decides whether a device is online: it has reported, and its last report is
/// at most <paramref name="maxSilence"/> old.
/// </summary>
/// <remarks>
/// The stored <see cref="SmartHomeDevice.IsCurrentlyOnline"/> only says that the
/// device has reported at some point. Do not show it to users as the status.
/// </remarks>
public sealed class DeviceConnectivity(TimeProvider clock, TimeSpan maxSilence)
{
    /// <summary>Records that the device itself was heard from just now.</summary>
    public void RecordReport(SmartHomeDevice device)
    {
        device.LastCommunicationTime = clock.GetUtcNow().UtcDateTime;
        device.IsCurrentlyOnline = true;
    }

    /// <summary>
    /// Whether the device is online now. Server clocks can disagree a little, so a
    /// report from the near future counts; one further ahead than the limit does not.
    /// </summary>
    public bool IsOnline(SmartHomeDevice device) =>
        device.IsCurrentlyOnline
        && (clock.GetUtcNow().UtcDateTime - device.LastCommunicationTime).Duration() <= maxSilence;
}

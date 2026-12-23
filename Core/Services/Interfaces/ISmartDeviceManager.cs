using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.DTOs;

namespace NexusHome.IoT.Core.Services.Interfaces;

public interface ISmartDeviceManager
{
    Task<IEnumerable<SmartHomeDevice>> GetAllDevicesAsync();
    Task<SmartHomeDevice?> GetDeviceByIdAsync(int deviceId);
    Task<SmartHomeDevice?> GetDeviceByIdAsync(string deviceId);
    /// <returns>True when any stored device has the identifier, inactive devices included.</returns>
    Task<bool> IsIdentifierInUseAsync(string deviceId);
    Task<SmartHomeDevice> AddDeviceAsync(SmartHomeDevice device);
    Task<SmartHomeDevice> UpdateDeviceAsync(SmartHomeDevice device);
    Task<bool> DeleteDeviceAsync(int deviceId);
    
    // Additional methods based on usage or implementation
    /// <returns>
    /// Whether the device was told to be on. Null when the device is unknown or the command could
    /// not be sent; nothing changes then.
    /// </returns>
    Task<bool?> ToggleDeviceAsync(int deviceId);
    Task ProcessTelemetryDataAsync(int deviceId, object telemetryData);
}

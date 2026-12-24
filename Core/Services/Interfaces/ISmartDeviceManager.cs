using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.DTOs;

namespace NexusHome.IoT.Core.Services.Interfaces;

public interface ISmartDeviceManager
{
    Task<PagedResponse<SmartHomeDevice>> GetDevicesAsync(DeviceCategory? category, int pageNumber, int pageSize);
    Task<SmartHomeDevice?> GetDeviceByIdAsync(int deviceId);
    Task<SmartHomeDevice?> GetDeviceByIdAsync(string deviceId);
    Task<bool> IsDeletedAsync(string deviceId);
    /// <summary>
    /// Stores a new device, or brings back the deleted one with this identifier, its history and any
    /// configuration or metadata that <paramref name="device"/> does not have.
    /// </summary>
    Task<SmartHomeDevice> AddDeviceAsync(SmartHomeDevice device);
    Task<SmartHomeDevice> UpdateDeviceAsync(int deviceId, DeviceUpdateRequestDto update, decimal maximumPowerRating);
    Task<bool> DeleteDeviceAsync(int deviceId);
    
    // Additional methods based on usage or implementation
    /// <param name="deviceId">Number of the device</param>
    /// <param name="on">The wanted state, or null for the other one than now</param>
    /// <returns>
    /// Whether the device was told to be on. Null when the device is unknown or the MQTT broker did
    /// not confirm the command; nothing is stored then.
    /// </returns>
    Task<bool?> ToggleDeviceAsync(int deviceId, bool? on = null);
    /// <returns>False when the MQTT broker did not confirm the command. True says nothing about what the device did.</returns>
    Task<bool> SendCommandAsync(string deviceId, Guid executionId, DeviceCommandRequestDto command);
    /// <returns>
    /// Null when the device is unknown. False, with nothing saved, when the interval overlaps a
    /// different one of this device.
    /// </returns>
    Task<bool?> SaveTelemetryAsync(DeviceTelemetryRequest telemetry);
    /// <summary>Records that the device itself says it is on or off.</summary>
    /// <returns>False when the device is unknown</returns>
    Task<bool> ConfirmStateAsync(int deviceId, bool isOn);
}

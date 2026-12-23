using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace NexusHome.IoT.Infrastructure.Services;

public class SmartDeviceManager : ISmartDeviceManager
{
    private static readonly JsonSerializerOptions TelemetryJson = new(JsonSerializerDefaults.Web);

    private readonly SmartHomeDbContext _context;
    private readonly ILogger<SmartDeviceManager> _logger;
    private readonly IMqttClientService _mqttService;
    private readonly DeviceConnectivity _connectivity;

    public SmartDeviceManager(
        SmartHomeDbContext context,
        ILogger<SmartDeviceManager> logger,
        IMqttClientService mqttService,
        DeviceConnectivity connectivity)
    {
        _context = context;
        _logger = logger;
        _mqttService = mqttService;
        _connectivity = connectivity;
    }

    public async Task<IEnumerable<SmartHomeDevice>> GetAllDevicesAsync()
    {
        var devices = await _context.SmartDevices
            .AsNoTracking()
            .Where(d => d.IsActive)
            .OrderBy(d => d.DeviceFriendlyName)
            .ToListAsync();
        devices.ForEach(ShowCurrentStatus);
        return devices;
    }

    // Callers send these objects to users, so they carry the current status instead
    // of the stored flag. Only for objects that are not saved afterwards.
    private void ShowCurrentStatus(SmartHomeDevice device) =>
        device.IsCurrentlyOnline = _connectivity.IsOnline(device);

    public async Task<SmartHomeDevice?> GetDeviceByIdAsync(int deviceId)
    {
        return await _context.SmartDevices
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.IsActive);
    }

    public async Task<SmartHomeDevice?> GetDeviceByIdAsync(string deviceId)
    {
        var device = await _context.SmartDevices
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == deviceId && d.IsActive);
        if (device != null)
        {
            ShowCurrentStatus(device);
        }

        return device;
    }
    
    public async Task<bool> IsIdentifierInUseAsync(string deviceId)
    {
        return await _context.SmartDevices.AnyAsync(d => d.UniqueDeviceIdentifier == deviceId);
    }

    // Overload for string identifier if needed, or stick to Int ID for internal, String for external
    // Interface defines Int currently.

    public async Task<SmartHomeDevice> AddDeviceAsync(SmartHomeDevice device)
    {
        device.CreatedAt = DateTime.UtcNow;
        device.UpdatedAt = device.CreatedAt;
        device.IsActive = true;
        // Registering a device is not a report from it, whatever the request says.
        device.IsCurrentlyOnline = false;
        
        _context.SmartDevices.Add(device);
        await _context.SaveChangesAsync();
        
        _logger.LogInformation("Device {DeviceId} ({Name}) added successfully", device.UniqueDeviceIdentifier, device.DeviceFriendlyName);
        
        // The device is already stored, so a missed announcement must not fail the request.
        await TryPublishAsync($"nexushome/devices/{device.UniqueDeviceIdentifier}/status",
            new { Status = "Added", Timestamp = DateTime.UtcNow });
        
        return device;
    }

    public async Task<SmartHomeDevice> UpdateDeviceAsync(SmartHomeDevice device)
    {
        var existingDevice = await _context.SmartDevices
            .FirstOrDefaultAsync(d => d.Id == device.Id);
        
        if (existingDevice == null)
            throw new ArgumentException($"Device {device.Id} not found");
        
        existingDevice.DeviceFriendlyName = device.DeviceFriendlyName;
        existingDevice.PhysicalLocation = device.PhysicalLocation;
        existingDevice.RoomAssignment = device.RoomAssignment;
        existingDevice.DeviceConfigurationJson = device.DeviceConfigurationJson;
        existingDevice.AdditionalMetadataJson = device.AdditionalMetadataJson;
        existingDevice.UpdatedAt = DateTime.UtcNow;
        
        await _context.SaveChangesAsync();
        
        _logger.LogInformation("Device {DeviceId} updated successfully", device.UniqueDeviceIdentifier);
        
        ShowCurrentStatus(existingDevice);
        return existingDevice;
    }

    public async Task<bool> DeleteDeviceAsync(int deviceId)
    {
        var device = await _context.SmartDevices.FindAsync(deviceId);
        
        if (device == null)
            return false;
        
        device.IsActive = false;
        device.UpdatedAt = DateTime.UtcNow;
        
        await _context.SaveChangesAsync();
        
        _logger.LogInformation("Device {DeviceId} marked as inactive", deviceId);
        
        return true;
    }

    public async Task<bool> ToggleDeviceAsync(int deviceId)
    {
        var device = await GetDeviceByIdAsync(deviceId);
        if (device == null)
            return false;
        
        // Refused rather than queued while offline: a toggle that arrives minutes
        // later would switch a physical device nobody is expecting to move.
        if (!await TryPublishAsync($"nexushome/commands/{device.UniqueDeviceIdentifier}",
                new { Command = "toggle", Timestamp = DateTime.UtcNow }))
        {
            return false;
        }

        _logger.LogInformation("Toggle command sent to device {DeviceId}", device.UniqueDeviceIdentifier);
        
        return true;
    }

    private async Task<bool> TryPublishAsync(string topic, object payload)
    {
        try
        {
            await _mqttService.PublishAsync(topic, JsonSerializer.Serialize(payload));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MQTT message to {Topic} was not sent", topic);
            return false;
        }
    }

    public async Task ProcessTelemetryDataAsync(int deviceId, object telemetryData)
    {
        var device = await GetDeviceByIdAsync(deviceId);
        if (device == null)
        {
            _logger.LogWarning("Telemetry received for unknown device ID {DeviceId}", deviceId);
            return;
        }
        
        var telemetry = new DeviceTelemetryRequest { DeviceId = device.UniqueDeviceIdentifier };
        if (telemetryData is JsonElement json)
        {
            telemetry.PowerConsumption = json.TryGetProperty("power", out var power) ? power.GetDecimal() : null;
            telemetry.Interval = json.TryGetProperty("interval", out var interval)
                ? interval.Deserialize<TelemetryInterval>(TelemetryJson)
                : null;
            // The limits that the API applies to the same telemetry.
            Validator.ValidateObject(telemetry, new ValidationContext(telemetry), validateAllProperties: true);
            if (telemetry.Interval != null)
            {
                Validator.ValidateObject(telemetry.Interval, new ValidationContext(telemetry.Interval), validateAllProperties: true);
            }
        }
        
        _connectivity.RecordReport(device);
        if (!await _context.SaveTelemetryAsync(device, telemetry))
        {
            _logger.LogWarning("Telemetry of device {DeviceId} was not saved: its interval overlaps a different one", device.UniqueDeviceIdentifier);
            return;
        }

        _logger.LogDebug("Telemetry processed for device {DeviceId}", device.UniqueDeviceIdentifier);
    }
}

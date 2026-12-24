using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace NexusHome.IoT.Infrastructure.Services;

public class SmartDeviceManager : ISmartDeviceManager
{
    private static readonly JsonSerializerOptions TelemetryJson = new(JsonSerializerDefaults.Web);

    // One per device. A toggle holds it from sending the command to storing the state that it
    // assumes, so what the device answers meanwhile is stored after that and wins.
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> SwitchLocks = new();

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

    public async Task<PagedResponse<SmartHomeDevice>> GetDevicesAsync(DeviceCategory? category, int pageNumber, int pageSize)
    {
        var matching = _context.SmartDevices
            .AsNoTracking()
            .Where(d => d.IsActive && (category == null || d.DeviceType == category));
        var devices = await matching
            .OrderBy(d => d.DeviceFriendlyName)
            .ThenBy(d => d.Id) // Names repeat; without this a device could be on two pages or on none.
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        devices.ForEach(ShowCurrentStatus);
        return new(devices, await matching.CountAsync(), pageNumber, pageSize);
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
    
    // Overload for string identifier if needed, or stick to Int ID for internal, String for external
    // Interface defines Int currently.

    public Task<bool> IsDeletedAsync(string deviceId) =>
        _context.SmartDevices.AnyAsync(d => d.UniqueDeviceIdentifier == deviceId && !d.IsActive);

    public async Task<SmartHomeDevice> AddDeviceAsync(SmartHomeDevice device)
    {
        device.CreatedAt = DateTime.UtcNow;
        device.UpdatedAt = device.CreatedAt;
        device.IsActive = true;
        // Registering a device is not a report from it, whatever the request says.
        device.IsCurrentlyOnline = false;
        
        var deleted = await _context.SmartDevices
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == device.UniqueDeviceIdentifier && !d.IsActive);
        if (deleted == null)
        {
            _context.SmartDevices.Add(device);
        }
        else
        {
            device.Id = deleted.Id;
            // SQL Server finds it in any case, but MQTT topics need the spelling that the device knows.
            device.UniqueDeviceIdentifier = deleted.UniqueDeviceIdentifier;
            device.DeviceConfigurationJson ??= deleted.DeviceConfigurationJson;
            device.AdditionalMetadataJson ??= deleted.AdditionalMetadataJson;
            _context.Entry(deleted).CurrentValues.SetValues(device);
            // It may measure another machine now, so its rules forget what they saw before.
            foreach (var rule in await _context.AutomationRules
                .Where(r => r.SmartHomeDeviceId == deleted.Id && r.TriggerType == IntelligentAutomationRule.PowerTrigger)
                .ToListAsync())
            {
                rule.Details = rule.Details.StartAgain(device.CreatedAt);
            }

            device = deleted;
        }

        await _context.SaveChangesAsync();
        // The rules were loaded only to change them. In the answer they would lead back to the device.
        _context.ChangeTracker.Clear();
        device.AssociatedAutomationRules = [];
        
        _logger.LogInformation("Device {DeviceId} ({Name}) added successfully", device.UniqueDeviceIdentifier, device.DeviceFriendlyName);
        
        return device;
    }

    public async Task<SmartHomeDevice> UpdateDeviceAsync(int deviceId, DeviceUpdateRequestDto update, decimal maximumPowerRating)
    {
        var existingDevice = await _context.SmartDevices
            .FirstOrDefaultAsync(d => d.Id == deviceId && d.IsActive);
        
        if (existingDevice == null)
            throw new KeyNotFoundException($"Device {deviceId} not found");
        
        existingDevice.DeviceFriendlyName = update.DeviceFriendlyName;
        existingDevice.DeviceDescription = update.DeviceDescription;
        existingDevice.MaximumPowerRating = maximumPowerRating;
        existingDevice.PhysicalLocation = update.PhysicalLocation;
        existingDevice.RoomAssignment = update.RoomAssignment;
        existingDevice.DeviceConfigurationJson = update.DeviceConfigurationJson;
        existingDevice.AdditionalMetadataJson = update.AdditionalMetadataJson;
        existingDevice.UpdatedAt = DateTime.UtcNow;
        
        await _context.SaveChangesAsync();
        
        _logger.LogInformation("Device {DeviceId} updated successfully", existingDevice.UniqueDeviceIdentifier);
        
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
        
        _logger.LogInformation("Device {DeviceId} deleted; its readings are kept", deviceId);
        
        return true;
    }

    public async Task<bool?> ToggleDeviceAsync(int deviceId)
    {
        var switchLock = SwitchLocks.GetOrAdd(deviceId, _ => new(1, 1));
        await switchLock.WaitAsync();
        try
        {
            return await ToggleLockedDeviceAsync(deviceId);
        }
        finally
        {
            switchLock.Release();
        }
    }

    private async Task<bool?> ToggleLockedDeviceAsync(int deviceId)
    {
        var device = await GetDeviceByIdAsync(deviceId);
        if (device == null)
            return null;
        
        // The wanted state rather than "toggle", so a message that arrives twice does no harm.
        var turnOn = !device.IsSwitchedOn;
        var command = turnOn ? "on" : "off";

        // Refused rather than queued while offline: a command that arrives minutes
        // later would switch a physical device nobody is expecting to move.
        if (!await TrySendAsync(device.UniqueDeviceIdentifier,
                new { Command = command, Timestamp = DateTime.UtcNow }))
        {
            return null;
        }

        device.CurrentStatus = turnOn ? DeviceOperationalStatus.ActiveAndRunning : DeviceOperationalStatus.InactiveOrIdle;
        device.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        _logger.LogInformation("Command {Command} sent to device {DeviceId}", command, device.UniqueDeviceIdentifier);
        
        return turnOn;
    }

    public Task<bool> SendCommandAsync(string deviceId, Guid executionId, DeviceCommandRequestDto command) =>
        TrySendAsync(deviceId, new
        {
            ExecutionId = executionId,
            Command = command.CommandType,
            Parameters = command.CommandParameters,
            Priority = command.PriorityLevel,
            command.TimeoutSeconds,
            command.RequireConfirmation,
            Timestamp = DateTime.UtcNow
        });

    private async Task<bool> TrySendAsync(string deviceId, object command)
    {
        try
        {
            await _mqttService.PublishAsync(DeviceTopics.Command(deviceId), JsonSerializer.Serialize(command));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The command to device {DeviceId} was not confirmed", deviceId);
            return false;
        }
    }

    public async Task<bool?> SaveTelemetryAsync(DeviceTelemetryRequest telemetry)
    {
        var device = await _context.SmartDevices
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == telemetry.DeviceId && d.IsActive);
        if (device == null)
            return null;

        _connectivity.RecordReport(device);
        return await _context.SaveTelemetryAsync(device, telemetry);
    }

    public async Task<bool> ConfirmStateAsync(int deviceId, bool isOn)
    {
        var switchLock = SwitchLocks.GetOrAdd(deviceId, _ => new(1, 1));
        await switchLock.WaitAsync();
        try
        {
            var device = await GetDeviceByIdAsync(deviceId);
            if (device == null)
                return false;

            _connectivity.RecordReport(device);
            device.CurrentStatus = isOn ? DeviceOperationalStatus.ActiveAndRunning : DeviceOperationalStatus.InactiveOrIdle;
            await _context.SaveChangesAsync();
            return true;
        }
        finally
        {
            switchLock.Release();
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

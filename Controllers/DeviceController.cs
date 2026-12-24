using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Application.DTOs;

namespace NexusHome.IoT.Controllers;

/// <summary>
/// Controller for managing smart home devices and their operations
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = "UserAccess")]
[Produces("application/json")]
public class DeviceController : ControllerBase
{
    private readonly SmartHomeDbContext _context;
    private readonly ISmartDeviceManager _deviceManager;
    private readonly DeviceConnectivity _connectivity;
    private readonly ILogger<DeviceController> _logger;

    public DeviceController(
        SmartHomeDbContext context,
        ISmartDeviceManager deviceManager,
        DeviceConnectivity connectivity,
        ILogger<DeviceController> logger)
    {
        _context = context;
        _deviceManager = deviceManager;
        _connectivity = connectivity;
        _logger = logger;
    }

    /// <summary>
    /// Get all smart home devices
    /// </summary>
    /// <returns>List of all registered devices</returns>
    /// <response code="200">Returns the list of devices</response>
    [HttpGet]
    [ProducesResponseType(typeof(IEnumerable<DeviceDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<DeviceDto>>> GetAllDevices()
    {
        try
        {
            var devices = await _context.SmartDevices
                .AsNoTracking()
                .Where(d => d.IsActive)
                .ToListAsync();

            _logger.LogInformation("Retrieved {Count} devices", devices.Count);
            return Ok(devices.Select(ToDto));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving devices");
            return StatusCode(500, new { error = "Failed to retrieve devices" });
        }
    }

    /// <summary>
    /// Get a specific device by ID
    /// </summary>
    /// <param name="deviceId">Unique device identifier</param>
    /// <returns>Device details</returns>
    /// <response code="200">Returns the device</response>
    /// <response code="404">Device not found</response>
    [HttpGet("{deviceId}")]
    [ProducesResponseType(typeof(DeviceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceDto>> GetDevice(string deviceId)
    {
        try
        {
            var device = await _context.SmartDevices
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == deviceId && d.IsActive);

            if (device == null)
            {
                _logger.LogWarning("Device {DeviceId} not found", deviceId);
                return NotFound(new { error = $"Device {deviceId} not found" });
            }

            return Ok(ToDto(device));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving device {DeviceId}", deviceId);
            return StatusCode(500, new { error = "Failed to retrieve device" });
        }
    }

    private DeviceDto ToDto(SmartHomeDevice device) => new()
    {
        Id = device.Id,
        DeviceId = device.UniqueDeviceIdentifier,
        Name = device.DeviceFriendlyName,
        Type = device.DeviceType.ToString(),
        Location = device.PhysicalLocation,
        IsOnline = _connectivity.IsOnline(device),
        IsActive = device.IsSwitchedOn,
        PowerConsumption = device.CurrentPowerConsumption,
        Manufacturer = device.ManufacturerName,
        Model = device.ModelNumber,
        FirmwareVersion = device.FirmwareVersion,
        LastSeen = DeviceConnectivity.LastReport(device)
    };

    /// <summary>
    /// Tell a device to switch on or off
    /// </summary>
    /// <param name="deviceId">Unique device identifier</param>
    /// <param name="on">The wanted state. Sending the same one again is harmless. Without it, the device switches off if it is on, and on if it is off</param>
    /// <returns>The state the device was told to take in <c>isActive</c>, not a confirmation from it</returns>
    /// <response code="200">Command sent</response>
    /// <response code="404">Device not found</response>
    /// <response code="503">Not confirmed by the MQTT broker; the stored state was not changed</response>
    [HttpPost("{deviceId}/toggle")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ToggleDevice(string deviceId, [FromQuery] bool? on = null)
    {
        try
        {
            var device = await _deviceManager.GetDeviceByIdAsync(deviceId);

            if (device == null)
            {
                return NotFound(new { error = $"Device {deviceId} not found" });
            }

            var isOn = await _deviceManager.ToggleDeviceAsync(device.Id, on);

            if (isOn == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { error = "The MQTT broker did not confirm the command, so the stored state was not changed. Check the broker, then try again." });
            }

            return Ok(new 
            { 
                message = $"Device {deviceId} was told to switch {(isOn.Value ? "on" : "off")}",
                isActive = isOn.Value,
                deviceId = deviceId
            });
        }
        catch (Exception ex) when (ex is not DbUpdateConcurrencyException)
        {
            _logger.LogError(ex, "Error toggling device {DeviceId}", deviceId);
            return StatusCode(500, new { error = "Failed to toggle device" });
        }
    }

    /// <summary>
    /// Submit device telemetry data
    /// </summary>
    /// <remarks>
    /// <c>powerConsumption</c> only updates the current power. Energy and cost are recorded from
    /// <c>interval</c>: average watts from a start to an end. Sending the same interval again is safe,
    /// and intervals may arrive late or leave gaps.
    /// </remarks>
    /// <param name="request">Telemetry data</param>
    /// <returns>Acceptance confirmation</returns>
    /// <response code="202">Telemetry stored, now or by an earlier identical request</response>
    /// <response code="400">Invalid telemetry data</response>
    /// <response code="409">The interval overlaps a different one of this device; nothing was changed</response>
    [HttpPost("telemetry")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SubmitTelemetry([FromBody] DeviceTelemetryRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var saved = await _deviceManager.SaveTelemetryAsync(request);

            if (saved == null)
            {
                return BadRequest(new { error = $"Device {request.DeviceId} not found" });
            }

            if (saved == false)
            {
                return Conflict(new { error = "The interval overlaps a different one of this device" });
            }

            _logger.LogInformation("Telemetry received from device {DeviceId}", request.DeviceId);

            return Accepted(new { message = "Telemetry data accepted", deviceId = request.DeviceId });
        }
        catch (Exception ex) when (ex is not DbUpdateConcurrencyException)
        {
            _logger.LogError(ex, "Error processing telemetry from device {DeviceId}", request.DeviceId);
            return StatusCode(500, new { error = "Failed to process telemetry" });
        }
    }

    /// <summary>
    /// Get energy consumption data for a specific device
    /// </summary>
    /// <param name="deviceId">Unique device identifier</param>
    /// <param name="from">Start date (optional, defaults to 7 days ago)</param>
    /// <param name="to">End date (optional, defaults to now)</param>
    /// <returns>Energy consumption data points</returns>
    /// <response code="200">Returns energy consumption data</response>
    /// <response code="404">Device not found</response>
    [HttpGet("{deviceId}/energy")]
    [ProducesResponseType(typeof(IEnumerable<EnergyConsumptionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IEnumerable<EnergyConsumptionDto>>> GetDeviceEnergy(
        string deviceId,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null)
    {
        try
        {
            var device = await _context.SmartDevices
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == deviceId);

            if (device == null)
            {
                return NotFound(new { error = $"Device {deviceId} not found" });
            }

            var startDate = from ?? DateTime.UtcNow.AddDays(-7);
            var endDate = to ?? DateTime.UtcNow;

            var energyData = await _context.EnergyConsumptions
                .AsNoTracking()
                .Where(e => e.SmartHomeDeviceId == device.Id && 
                           e.MeasurementTimestamp >= startDate && 
                           e.MeasurementTimestamp <= endDate)
                .OrderBy(e => e.MeasurementTimestamp)
                .Select(e => new EnergyConsumptionDto
                {
                    Timestamp = e.MeasurementTimestamp,
                    IntervalEnd = e.IntervalEnd,
                    IsLegacy = e.IntervalEnd == null,
                    PowerConsumptionKwh = e.PowerConsumptionKilowattHours,
                    Voltage = e.VoltageReading,
                    Current = e.CurrentReading,
                    Frequency = e.FrequencyReading,
                    PowerFactor = e.PowerFactorReading,
                    CostEstimate = e.CostEstimate
                })
                .ToListAsync();

            _logger.LogInformation("Retrieved {Count} energy records for device {DeviceId}", 
                energyData.Count, deviceId);

            return Ok(energyData);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving energy data for device {DeviceId}", deviceId);
            return StatusCode(500, new { error = "Failed to retrieve energy data" });
        }
    }
}

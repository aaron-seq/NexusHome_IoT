using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace NexusHome.IoT.API.Controllers;

[Authorize(Policy = "UserAccess")]
[ApiController]
[Route("api/v1/[controller]")]
[RequestSizeLimit(64 * 1024)]
public class SmartDevicesController : ControllerBase
{
    private const int MaxPageSize = 100;

    private readonly ISmartDeviceManager _deviceManager;

    public SmartDevicesController(ISmartDeviceManager deviceManager)
    {
        _deviceManager = deviceManager ?? throw new ArgumentNullException(nameof(deviceManager));
    }

    /// <summary>
    /// List registered devices by name, one page at a time
    /// </summary>
    /// <param name="deviceCategory">Only this category, for example <c>lighting</c></param>
    /// <param name="pageNumber">Page, starting at 1</param>
    /// <param name="pageSize">Devices per page</param>
    [HttpGet]
    public async Task<ActionResult<PagedResponse<SmartHomeDevice>>> GetDevicesAsync(
        [FromQuery] DeviceCategory? deviceCategory = null,
        [FromQuery, Range(1, int.MaxValue / MaxPageSize)] int pageNumber = 1,
        [FromQuery, Range(1, MaxPageSize)] int pageSize = 50) =>
        Ok(await _deviceManager.GetDevicesAsync(deviceCategory, pageNumber, pageSize));

    [HttpGet("{deviceId}")]
    public async Task<ActionResult<SmartHomeDevice>> GetDeviceByIdAsync(string deviceId)
    {
        var device = await _deviceManager.GetDeviceByIdAsync(deviceId);
        if (device == null) return DeviceNotFound(deviceId);
        return Ok(device);
    }

    /// <summary>
    /// Register a device. The identifier of a deleted device brings it back with its history and the new details
    /// </summary>
    /// <remarks>Configuration and metadata of a deleted device are kept unless new ones are sent.</remarks>
    [HttpPost]
    [Authorize(Policy = "AdminAccess")]
    public async Task<ActionResult<SmartHomeDevice>> RegisterDeviceAsync([FromBody] SmartHomeDevice device)
    {
        var existing = await _deviceManager.GetDeviceByIdAsync(device.UniqueDeviceIdentifier);
        if (existing != null)
        {
            return Conflict(new { error = DuplicateDeviceMessage(device.UniqueDeviceIdentifier) });
        }

        // Only for new identifiers. Earlier versions took any, and those devices can be brought back.
        if (!Regex.IsMatch(device.UniqueDeviceIdentifier, @"\A[A-Za-z0-9][A-Za-z0-9._:-]{1,98}[A-Za-z0-9]\z")
            && !await _deviceManager.IsDeletedAsync(device.UniqueDeviceIdentifier))
        {
            ModelState.AddModelError(nameof(device.UniqueDeviceIdentifier),
                "The identifier must have 3 to 100 letters, digits or - _ . : and start and end with a letter or digit.");
            return ValidationProblem(ModelState);
        }

        // The server sets these, whatever the request says. Linked records are not
        // part of registering a device.
        device.Id = 0;
        device.CreatedByUserId = User.FindFirst("id")?.Value;
        device.ModifiedByUserId = null;
        device.RowVersion = [];
        device.EnergyConsumptionHistory = [];
        device.MaintenanceHistory = [];
        device.GeneratedAlerts = [];
        device.AssociatedAutomationRules = [];
        device.TelemetryReadings = [];

        try
        {
            var created = await _deviceManager.AddDeviceAsync(device);
            // MVC drops the Async suffix from action names, so nameof() would not resolve.
            return CreatedAtAction("GetDeviceById", new { deviceId = created.UniqueDeviceIdentifier }, created);
        }
        catch (DbUpdateException)
        {
            // Covers another request that registered the identifier, or brought it back,
            // after the lookup above. Any other error is not a duplicate, so it goes to
            // the error handler.
            if (await _deviceManager.GetDeviceByIdAsync(device.UniqueDeviceIdentifier) == null)
            {
                throw;
            }

            return Conflict(new { error = DuplicateDeviceMessage(device.UniqueDeviceIdentifier) });
        }
    }

    private static string DuplicateDeviceMessage(string deviceIdentifier) =>
        $"Device with this identifier already exists: {deviceIdentifier}";

    /// <summary>
    /// Replace the name, description, location, room, maximum power, configuration and metadata of a device
    /// </summary>
    /// <remarks>Fields that are left out are cleared.</remarks>
    [HttpPut("{deviceId}")]
    [Authorize(Policy = "AdminAccess")]
    public async Task<ActionResult<SmartHomeDevice>> UpdateDeviceAsync(string deviceId, [FromBody] DeviceUpdateRequestDto update)
    {
        if (update.UniqueDeviceIdentifier != deviceId) return BadRequest("ID mismatch");
        var existing = await _deviceManager.GetDeviceByIdAsync(deviceId);
        if (existing == null) return DeviceNotFound(deviceId);

        // A client that sends back what it read sends both names, but changes only one.
        var power = new[] { update.MaximumPowerRating, update.MaximumPowerRatingWatts }
            .OfType<decimal>()
            .OrderBy(sent => sent == existing.MaximumPowerRating)
            .FirstOrDefault();
        // Devices from before the range keep their value until somebody changes it.
        var errors = new List<ValidationResult>();
        if (power != existing.MaximumPowerRating && !Validator.TryValidateProperty(power,
                new ValidationContext(existing) { MemberName = nameof(existing.MaximumPowerRating) }, errors))
        {
            ModelState.AddModelError(nameof(existing.MaximumPowerRating), errors[0].ErrorMessage!);
            return ValidationProblem(ModelState);
        }

        return Ok(await _deviceManager.UpdateDeviceAsync(existing.Id, update, power));
    }

    /// <summary>
    /// Delete a device. Its readings are kept; registering its identifier again brings it back
    /// </summary>
    /// <param name="deviceId">Unique device identifier</param>
    /// <param name="forceDelete">Delete the device even if it is online</param>
    [HttpDelete("{deviceId}")]
    [Authorize(Policy = "AdminAccess")]
    public async Task<IActionResult> DeleteDeviceAsync(string deviceId, [FromQuery] bool forceDelete = false)
    {
        var existing = await _deviceManager.GetDeviceByIdAsync(deviceId);
        if (existing == null) return DeviceNotFound(deviceId);
        if (existing.IsCurrentlyOnline && !forceDelete)
        {
            return Conflict(new { error = $"Cannot delete online device {deviceId}. Add ?forceDelete=true to delete it anyway." });
        }

        await _deviceManager.DeleteDeviceAsync(existing.Id);
        return NoContent();
    }
    
    /// <summary>
    /// Tell a device to switch on or off
    /// </summary>
    /// <param name="deviceId">Unique device identifier</param>
    /// <param name="on">The wanted state. Sending the same one again is harmless. Without it, the device switches off if it is on, and on if it is off</param>
    [HttpPost("{deviceId}/toggle")]
    public async Task<IActionResult> ToggleDeviceAsync(string deviceId, [FromQuery] bool? on = null)
    {
        var existing = await _deviceManager.GetDeviceByIdAsync(deviceId);
        if (existing == null) return DeviceNotFound(deviceId);

        if (await _deviceManager.ToggleDeviceAsync(existing.Id, on) == null)
        {
            return CommandNotAccepted("The MQTT broker did not confirm the command, so the stored state was not changed. Check the broker, then try again.");
        }

        return Accepted();
    }

    /// <summary>
    /// Send a command to an online device
    /// </summary>
    /// <remarks>
    /// Accepted means that the MQTT broker has the command, not that the device obeyed. The on/off
    /// state that the API shows follows the toggle endpoints and what the device publishes over MQTT.
    /// </remarks>
    [HttpPost("{deviceId}/commands")]
    [Authorize(Policy = "AdminAccess")]
    public async Task<IActionResult> SendCommandAsync(string deviceId, [FromBody] DeviceCommandRequestDto command)
    {
        if (command.DeviceIdentifier != null && command.DeviceIdentifier != deviceId) return BadRequest("ID mismatch");

        var device = await _deviceManager.GetDeviceByIdAsync(deviceId);
        if (device == null) return DeviceNotFound(deviceId);
        if (!device.IsCurrentlyOnline)
        {
            return CommandNotAccepted($"Device is offline or unreachable: {deviceId}");
        }

        var executionId = Guid.NewGuid();
        if (!await _deviceManager.SendCommandAsync(device.UniqueDeviceIdentifier, executionId, command))
        {
            return CommandNotAccepted("The MQTT broker did not confirm the command. Check the broker, then try again.");
        }

        return Accepted(new { executionId, deviceId, commandType = command.CommandType, status = "queued" });
    }

    /// <summary>
    /// Submit telemetry of a device, by the same rules as <c>/api/Device/telemetry</c>
    /// </summary>
    /// <remarks>
    /// <c>powerConsumption</c> only updates the current power; energy and cost are recorded from
    /// <c>interval</c>. Processed means stored, now or by an earlier identical request. An interval
    /// that overlaps a different one of this device gets 409, and nothing is changed.
    /// </remarks>
    [HttpPost("{deviceId}/telemetry")]
    public async Task<IActionResult> SubmitTelemetryAsync(string deviceId, [FromBody] DeviceTelemetryRequest telemetry)
    {
        if (telemetry.DeviceId != deviceId) return BadRequest("ID mismatch");

        var saved = await _deviceManager.SaveTelemetryAsync(telemetry);
        if (saved == null) return DeviceNotFound(deviceId);
        if (saved == false) return Conflict(new { error = "The interval overlaps a different one of this device" });

        return Accepted(new { processingId = Guid.NewGuid(), deviceId, timestamp = DateTime.UtcNow, status = "processed" });
    }

    private ObjectResult DeviceNotFound(string deviceId) =>
        Problem(statusCode: StatusCodes.Status404NotFound, title: "Device not found", detail: $"No device has the identifier {deviceId}.");

    private ObjectResult CommandNotAccepted(string reason) =>
        Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Command not accepted", detail: reason);
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Application.DTOs;

namespace NexusHome.IoT.Controllers;

/// <summary>
/// Controller for managing automation rules
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = "UserAccess")]
[Produces("application/json")]
public class AutomationController : ControllerBase
{
    private readonly SmartHomeDbContext _context;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _clock;
    private readonly ILogger<AutomationController> _logger;

    public AutomationController(
        SmartHomeDbContext context, IHostEnvironment environment, TimeProvider clock, ILogger<AutomationController> logger)
    {
        _context = context;
        _environment = environment;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Get all automation rules
    /// </summary>
    /// <returns>List of automation rules</returns>
    /// <response code="200">Returns the list of rules</response>
    [HttpGet("rules")]
    [ProducesResponseType(typeof(IEnumerable<AutomationRuleDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<AutomationRuleDto>>> GetRules()
    {
        try
        {
            var rules = await _context.AutomationRules
                .AsNoTracking()
                .Include(r => r.SmartHomeDevice)
                .OrderByDescending(r => r.Priority)
                .ToListAsync();

            _logger.LogInformation("Retrieved {Count} automation rules", rules.Count);
            return Ok(rules.ConvertAll(ToDto));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving automation rules");
            return StatusCode(500, new { error = "Failed to retrieve rules" });
        }
    }

    /// <summary>
    /// Get a specific automation rule
    /// </summary>
    /// <param name="id">Rule ID</param>
    /// <returns>Automation rule details</returns>
    /// <response code="200">Returns the rule</response>
    /// <response code="404">Rule not found</response>
    [HttpGet("rules/{id}")]
    [ProducesResponseType(typeof(AutomationRuleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AutomationRuleDto>> GetRule(int id)
    {
        try
        {
            var rule = await _context.AutomationRules
                .AsNoTracking()
                .Include(r => r.SmartHomeDevice)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (rule == null)
            {
                return NotFound(new { error = $"Rule {id} not found" });
            }

            return Ok(ToDto(rule));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving rule {Id}", id);
            return StatusCode(500, new { error = "Failed to retrieve rule" });
        }
    }

    /// <summary>
    /// Create a new automation rule
    /// </summary>
    /// <param name="request">Rule details</param>
    /// <returns>Created rule</returns>
    /// <response code="201">Rule created successfully</response>
    /// <response code="400">Invalid rule data</response>
    [HttpPost("rules")]
    [Authorize(Policy = "AdminAccess")]
    [ProducesResponseType(typeof(AutomationRuleDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AutomationRuleDto>> CreateRule([FromBody] CreateAutomationRuleRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var rule = new IntelligentAutomationRule
            {
                Name = request.Name,
                Details = new RuleDetails { Description = request.Description },
                Priority = request.Priority,
                IsActive = request.IsEnabled,
                CreatedAt = _clock.GetUtcNow().UtcDateTime
            };
            if (!await SetTriggerAsync(rule, request.Trigger!))
            {
                return ValidationProblem(ModelState);
            }

            _context.AutomationRules.Add(rule);
            await _context.SaveChangesAsync();

            _logger.LogInformation("Created automation rule {Id}: {Name}", rule.Id, rule.Name);

            return CreatedAtAction(nameof(GetRule), new { id = rule.Id }, ToDto(rule));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating automation rule");
            return StatusCode(500, new { error = "Failed to create rule" });
        }
    }

    /// <summary>
    /// Update an existing automation rule
    /// </summary>
    /// <param name="id">Rule ID</param>
    /// <param name="request">Updated rule details</param>
    /// <returns>Success response</returns>
    /// <response code="200">Rule updated successfully</response>
    /// <response code="404">Rule not found</response>
    /// <response code="400">Invalid update data</response>
    /// <response code="409">The rule was changed at the same time. Nothing was saved; try again</response>
    [HttpPut("rules/{id}")]
    [Authorize(Policy = "AdminAccess")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateRule(int id, [FromBody] UpdateAutomationRuleRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(ModelState);
        }

        try
        {
            var rule = await _context.AutomationRules.FirstOrDefaultAsync(r => r.Id == id);

            if (rule == null)
            {
                return NotFound(new { error = $"Rule {id} not found" });
            }

            // Update only provided fields
            if (request.Trigger != null && !await SetTriggerAsync(rule, request.Trigger))
            {
                return ValidationProblem(ModelState);
            }

            if (request.Name != null) rule.Name = request.Name;
            if (request.Description != null) rule.Details = rule.Details with { Description = request.Description };
            if (request.Priority.HasValue) rule.Priority = request.Priority.Value;
            if (request.IsEnabled is { } isEnabled && isEnabled != rule.IsActive)
            {
                rule.IsActive = isEnabled;
                // What happened while it was off must not run it once it is on again.
                rule.Details = rule.Details.StartAgain(_clock.GetUtcNow().UtcDateTime);
            }

            await _context.SaveChangesAsync();

            _logger.LogInformation("Updated automation rule {Id}", id);

            return Ok(new { message = $"Rule {id} updated successfully" });
        }
        catch (DbUpdateConcurrencyException)
        {
            return ChangedMeanwhile(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating rule {Id}", id);
            return StatusCode(500, new { error = "Failed to update rule" });
        }
    }

    /// <summary>
    /// Delete an automation rule
    /// </summary>
    /// <param name="id">Rule ID</param>
    /// <returns>Success response</returns>
    /// <response code="204">Rule deleted successfully</response>
    /// <response code="404">Rule not found</response>
    /// <response code="409">The rule was changed at the same time. Nothing was deleted; try again</response>
    [HttpDelete("rules/{id}")]
    [Authorize(Policy = "AdminAccess")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteRule(int id)
    {
        try
        {
            var rule = await _context.AutomationRules.FirstOrDefaultAsync(r => r.Id == id);

            if (rule == null)
            {
                return NotFound(new { error = $"Rule {id} not found" });
            }

            _context.AutomationRules.Remove(rule);
            await _context.SaveChangesAsync();

            _logger.LogInformation("Deleted automation rule {Id}", id);

            return NoContent();
        }
        catch (DbUpdateConcurrencyException)
        {
            return ChangedMeanwhile(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting rule {Id}", id);
            return StatusCode(500, new { error = "Failed to delete rule" });
        }
    }

    private ConflictObjectResult ChangedMeanwhile(int id) =>
        Conflict(new { error = $"Rule {id} was changed at the same time. Try again." });

    /// <summary>
    /// Gives the rule a trigger, or adds a model error if the device cannot have one
    /// </summary>
    private async Task<bool> SetTriggerAsync(IntelligentAutomationRule rule, PowerTriggerDto trigger)
    {
        var device = await _context.SmartDevices
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == trigger.DeviceId && d.IsActive);
        if (device == null || AutomationRuleEngine.IsSimulated(device, _environment))
        {
            ModelState.AddModelError("Trigger.DeviceId", device == null
                ? $"There is no device {trigger.DeviceId}."
                : $"{trigger.DeviceId} is a demo device, and its readings are simulated.");
            return false;
        }

        var power = new PowerLimit(trigger.Comparison!, trigger.Watts!.Value, trigger.Minutes!.Value);
        if (rule.SmartHomeDeviceId == device.Id && rule.Details.Power == power)
        {
            // A form sent it back unchanged, so the rule goes on from where it is.
            return true;
        }

        rule.TriggerType = IntelligentAutomationRule.PowerTrigger;
        rule.SmartHomeDevice = device;
        rule.Condition = $"Uses {power}";
        rule.Action = "Create an alert";
        rule.Details = (rule.Details with { Power = power }).StartAgain(_clock.GetUtcNow().UtcDateTime);
        return true;
    }

    private AutomationRuleDto ToDto(IntelligentAutomationRule rule)
    {
        var details = rule.Details;
        var reason = AutomationRuleEngine.WhyNotRunnable(rule, _environment);
        return new AutomationRuleDto
        {
            Id = rule.Id,
            Name = rule.Name,
            Description = details.Description,
            IsEnabled = rule.IsActive,
            IsRunnable = reason == null,
            NotRunnableReason = reason,
            Trigger = details.Power is not { } power ? null : new PowerTriggerDto
            {
                DeviceId = rule.SmartHomeDevice?.UniqueDeviceIdentifier,
                Comparison = power.Comparison,
                Watts = power.Watts,
                Minutes = power.Minutes
            },
            TriggerCondition = rule.Condition,
            ActionCommand = rule.Action,
            Priority = rule.Priority,
            CreatedAt = rule.CreatedAt,
            LastExecuted = rule.LastExecuted
        };
    }
}

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using NexusHome.IoT.Core.Domain;

namespace NexusHome.IoT.Application.DTOs;

/// <summary>
/// Automation rule information
/// </summary>
public class AutomationRuleDto
{
    public int Id { get; set; }
    
    [Required]
    public string Name { get; set; } = string.Empty;
    
    public string? Description { get; set; }
    
    /// <summary>
    /// Whether the rule is turned on. It runs only if it is also runnable
    /// </summary>
    public bool IsEnabled { get; set; }
    
    /// <summary>
    /// False for a rule that can never run as it is
    /// </summary>
    public bool IsRunnable { get; set; }
    
    /// <summary>
    /// Why the rule is not runnable
    /// </summary>
    public string? NotRunnableReason { get; set; }
    
    /// <summary>
    /// Missing for a rule that was saved as text
    /// </summary>
    public PowerTriggerDto? Trigger { get; set; }
    
    /// <summary>
    /// The trigger in words
    /// </summary>
    public string TriggerCondition { get; set; } = string.Empty;
    
    /// <summary>
    /// What the rule does, in words
    /// </summary>
    public string ActionCommand { get; set; } = string.Empty;
    
    public int Priority { get; set; }
    
    public DateTime CreatedAt { get; set; }
    
    public DateTime? LastExecuted { get; set; }
}

/// <summary>
/// A device was measured below or above a limit for some minutes
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class PowerTriggerDto : IValidatableObject
{
    /// <summary>
    /// Unique identifier of a registered device
    /// </summary>
    [Required]
    public string? DeviceId { get; set; }
    
    /// <summary>
    /// "below" or "above". The limit itself is neither
    /// </summary>
    [Required]
    [AllowedValues(PowerLimit.Below, PowerLimit.Above)]
    public string? Comparison { get; set; }
    
    /// <summary>
    /// The limit in watts
    /// </summary>
    [Required]
    [Range(0, TelemetryInterval.MaxWatts)]
    public decimal? Watts { get; set; }
    
    /// <summary>
    /// How long the power must stay below or above the limit, at most a day
    /// </summary>
    [Required]
    [Range(1, 1440)]
    public int? Minutes { get; set; }
    
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Watts == (Comparison == PowerLimit.Below ? 0 : (decimal)TelemetryInterval.MaxWatts))
        {
            yield return new ValidationResult($"Power is never {Comparison} {Watts} W.", [nameof(Watts)]);
        }
    }
}

/// <summary>
/// Request to create a new automation rule. It creates an alert each time its trigger is met
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class CreateAutomationRuleRequest
{
    [Required]
    [StringLength(100, MinimumLength = 3)]
    public string Name { get; set; } = string.Empty;
    
    [StringLength(500)]
    public string? Description { get; set; }
    
    [Required]
    public PowerTriggerDto? Trigger { get; set; }
    
    [Range(1, 10)]
    public int Priority { get; set; } = 5;
    
    public bool IsEnabled { get; set; } = true;
}

/// <summary>
/// Request to update an existing automation rule. What is left out stays as it is
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class UpdateAutomationRuleRequest
{
    [StringLength(100, MinimumLength = 3)]
    public string? Name { get; set; }
    
    [StringLength(500)]
    public string? Description { get; set; }
    
    /// <summary>
    /// Replaces the whole trigger. A rule that was saved as text becomes runnable
    /// </summary>
    public PowerTriggerDto? Trigger { get; set; }
    
    [Range(1, 10)]
    public int? Priority { get; set; }
    
    public bool? IsEnabled { get; set; }
}

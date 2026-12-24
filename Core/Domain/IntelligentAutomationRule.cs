using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexusHome.IoT.Core.Domain
{
    /// <summary>
    /// A rule that someone made. <see cref="BaseEntity.IsActive"/> says whether it is turned on.
    /// </summary>
    public class IntelligentAutomationRule : BaseEntity
    {
        /// <summary>The <see cref="TriggerType"/> of the rules that can run.</summary>
        public const string PowerTrigger = "Power";

        private static readonly JsonSerializerOptions DetailsJson = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public string Name { get; set; } = string.Empty;

        /// <summary><see cref="PowerTrigger"/>, or anything else for a rule that was saved as free text.</summary>
        public string TriggerType { get; set; } = string.Empty;

        /// <summary>The trigger in words. It is all that a free-text rule has.</summary>
        public string Condition { get; set; } = string.Empty;

        public string Action { get; set; } = string.Empty;
        public int? SmartHomeDeviceId { get; set; }

        /// <summary>Not used: <see cref="BaseEntity.IsActive"/> turns a rule on. Here until a migration drops the column.</summary>
        public bool IsEnabled { get; set; } = true;

        public DateTime? LastExecuted { get; set; }
        public int ExecutionCount { get; set; }
        public int Priority { get; set; } = 5;

        /// <summary>
        /// <see cref="Details"/> as JSON. An update fails if it changed since the rule was read, so that a
        /// check and someone who edits the rule at the same time cannot undo each other's change.
        /// </summary>
        [ConcurrencyCheck]
        public string? SerializedConditions { get; set; }

        /// <summary>Only in rules from earlier versions, which repeated <see cref="Action"/> here.</summary>
        public string? SerializedActions { get; set; }

        public virtual SmartHomeDevice? SmartHomeDevice { get; set; }

        [NotMapped]
        [JsonIgnore]
        public RuleDetails Details
        {
            get
            {
                try
                {
                    return JsonSerializer.Deserialize<RuleDetails>(SerializedConditions ?? "{}", DetailsJson) ?? new();
                }
                catch (JsonException)
                {
                    // Not written by this application, so it is one more rule that cannot run.
                    return new();
                }
            }
            set => SerializedConditions = JsonSerializer.Serialize(value, DetailsJson);
        }
    }

    /// <summary>The parts of a rule that have no column of their own.</summary>
    public sealed record RuleDetails
    {
        public string? Description { get; init; }

        /// <summary>Null for a free-text rule.</summary>
        public PowerLimit? Power { get; init; }

        /// <summary>
        /// Whether the power was on the other side of the limit since the last run. Without that, a rule
        /// would run again at every check, and for a machine that was never on.
        /// </summary>
        public bool IsArmed { get; init; }

        /// <summary>UTC. What a device measured before this does not count any more.</summary>
        public DateTime? Since { get; init; }

        /// <summary>What earlier versions stored here.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Other { get; init; }

        /// <summary>Only what is measured from now on counts.</summary>
        public RuleDetails StartAgain(DateTime now) => this with { IsArmed = false, Since = now };
    }

    /// <param name="Comparison">"below" or "above"</param>
    /// <param name="Watts">The limit, which itself is neither below nor above</param>
    /// <param name="Minutes">How long the power must stay there</param>
    public sealed record PowerLimit(string Comparison, decimal Watts, int Minutes)
    {
        public const string Below = "below";
        public const string Above = "above";

        public bool IsMetBy(decimal watts) => Comparison == Below ? watts < Watts : watts > Watts;

        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{(Comparison == Below ? "less" : "more")} than {Watts:0.####} W for {Minutes} {(Minutes == 1 ? "minute" : "minutes")}");
    }
}

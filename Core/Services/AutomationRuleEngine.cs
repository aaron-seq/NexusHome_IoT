using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.Core.Services;

/// <summary>
/// Raises an alert when a device was measured below or above the limit of a rule for all its minutes.
/// </summary>
/// <remarks>
/// Only measured intervals are proof: they must follow each other, cover all the minutes and have just ended.
/// The average of an interval hides peaks that are shorter than it. A rule runs once, and again only after an
/// interval on the other side of the limit. Both are saved together with the alert, so a restart repeats nothing.
/// </remarks>
public sealed class AutomationRuleEngine(
    SmartHomeDbContext context,
    DeviceAlerts alerts,
    IHostEnvironment environment,
    TimeProvider clock,
    ILogger<AutomationRuleEngine> logger) : IAutomationRuleEngine
{
    /// <summary>Allows for rounded times. A missing reading is longer, so the minutes start again after it.</summary>
    private static readonly TimeSpan LongestGap = TimeSpan.FromSeconds(5);

    /// <summary>How long after its end an interval still says something about now.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    /// <summary>Why a rule can never run as it is, for people to read. Null if it can.</summary>
    public static string? WhyNotRunnable(IntelligentAutomationRule rule, IHostEnvironment environment) =>
        rule.Details.Power == null ? "This rule was saved as text, which cannot run. Give it a trigger or delete it."
        : rule.SmartHomeDevice is not { IsActive: true } device ? "The device of this rule was deleted."
        : IsSimulated(device, environment) ? "The device of this rule is a demo device, and its readings are simulated."
        : null;

    /// <summary>Development invents readings for the devices that nobody registered.</summary>
    public static bool IsSimulated(SmartHomeDevice device, IHostEnvironment environment) =>
        environment.IsDevelopment() && device.CreatedByUserId == null;

    public async Task EvaluateRulesAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var rules = (await context.AutomationRules
            .Include(rule => rule.SmartHomeDevice)
            .Where(rule => rule.IsActive && rule.TriggerType == IntelligentAutomationRule.PowerTrigger)
            .ToListAsync(cancellationToken))
            .Where(rule => WhyNotRunnable(rule, environment) == null)
            .ToList();
        if (rules.Count == 0)
        {
            return;
        }

        // ponytail: one query for all rules, so the longest one decides how far back it reads for every device.
        // Read per device if homes with day-long rules on many devices turn out slow.
        var oldest = now - MaxAge - LongestGap - TimeSpan.FromMinutes(rules.Max(rule => rule.Details.Power!.Minutes));
        var oldestStart = oldest - TelemetryInterval.MaxLength;
        var devices = rules.Select(rule => rule.SmartHomeDevice!.Id).Distinct().ToList();
        var readings = (await context.EnergyConsumptions
            .Where(reading => devices.Contains(reading.SmartHomeDeviceId)
                && reading.MeasurementTimestamp > oldestStart
                && reading.IntervalEnd > oldest && reading.IntervalEnd <= now)
            .OrderBy(reading => reading.MeasurementTimestamp)
            .Select(reading => new Reading(reading.SmartHomeDeviceId, reading.MeasurementTimestamp,
                reading.IntervalEnd!.Value, reading.PowerConsumptionKilowattHours))
            .ToListAsync(cancellationToken))
            .ToLookup(reading => reading.DeviceId);

        foreach (var rule in rules)
        {
            await EvaluateAsync(rule, readings[rule.SmartHomeDevice!.Id], now, cancellationToken);
        }
    }

    private async Task EvaluateAsync(
        IntelligentAutomationRule rule, IEnumerable<Reading> readings, DateTime now, CancellationToken cancellationToken)
    {
        var details = rule.Details;
        var power = details.Power!;
        var (isArmed, since, runs) = (details.IsArmed, details.Since, false);
        DateTime? metSince = null;
        DateTime? lastEnd = null;
        foreach (var reading in readings)
        {
            var isNew = since == null || reading.End > since;
            if (!power.IsMetBy(reading.AverageWatts))
            {
                metSince = null;
                if (isNew && !isArmed)
                {
                    (isArmed, since) = (true, reading.End);
                }
            }
            else
            {
                if (metSince == null || reading.Start - lastEnd > LongestGap)
                {
                    metSince = reading.Start;
                }

                if (isNew && isArmed && reading.End - metSince >= TimeSpan.FromMinutes(power.Minutes)
                    && reading.End >= now - MaxAge)
                {
                    (isArmed, since, runs) = (false, reading.End, true);
                }
            }

            lastEnd = reading.End;
        }

        if (!runs && isArmed == details.IsArmed)
        {
            return;
        }

        rule.Details = details with { IsArmed = isArmed, Since = since };
        try
        {
            if (runs)
            {
                rule.LastExecuted = now;
                rule.ExecutionCount++;
                var device = rule.SmartHomeDevice!;
                // Saves the rule too.
                await alerts.RaiseAsync(device, "PowerRule", AlertSeverity.Information,
                    $"{rule.Name}: {device.DeviceFriendlyName} used {power}.", now, cancellationToken);
            }
            else
            {
                await context.SaveChangesAsync(cancellationToken);
            }
        }
        catch (DbUpdateException ex)
        {
            // Mostly someone who changed or deleted the rule just now. Nothing was saved, so the next check starts
            // from what is stored then. Forget the changes, or saving the next rule would try them again.
            logger.LogWarning(ex, "Rule {RuleId} could not be saved after a check", rule.Id);
            foreach (var entry in context.ChangeTracker.Entries().Where(entry => entry.State != EntityState.Unchanged).ToList())
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    private sealed record Reading(int DeviceId, DateTime Start, DateTime End, decimal KilowattHours)
    {
        /// <summary>Rounded, because energy is stored rounded: exactly 5 W must not come back as less.</summary>
        public decimal AverageWatts { get; } =
            Math.Round(KilowattHours * 1000m * TimeSpan.TicksPerHour / (End - Start).Ticks, 2);
    }
}

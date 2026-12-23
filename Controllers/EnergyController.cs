using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Application.DTOs;

namespace NexusHome.IoT.Controllers;

/// <summary>
/// Controller for energy consumption analytics and cost analysis
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = "UserAccess")]
[Produces("application/json")]
public class EnergyController : ControllerBase
{
    // A device is part of the forecast if its intervals cover a day in total, and most
    // of the time since the first one. Otherwise too much of its use is unknown.
    private const long MinimumCoveredTicks = TimeSpan.TicksPerDay;
    private const decimal MinimumCoverage = 0.75m;

    private readonly SmartHomeDbContext _context;
    private readonly ILogger<EnergyController> _logger;

    public EnergyController(SmartHomeDbContext context, ILogger<EnergyController> logger)
    {
        _context = context;
        _logger = logger;
    }

    /// <summary>
    /// Get total energy consumption summary for a period
    /// </summary>
    /// <param name="from">Start date (optional, defaults to 30 days ago)</param>
    /// <param name="to">End date (optional, defaults to now)</param>
    /// <returns>Energy consumption summary</returns>
    /// <response code="200">Returns consumption summary</response>
    [HttpGet("consumption")]
    [ProducesResponseType(typeof(EnergyConsumptionSummaryDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<EnergyConsumptionSummaryDto>> GetConsumption(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null)
    {
        try
        {
            var startDate = from ?? DateTime.UtcNow.AddDays(-30);
            var endDate = to ?? DateTime.UtcNow;

            // Aggregation runs in the database; materialising every reading in
            // the window would grow linearly with device count and retention.
            var readingsInPeriod = _context.EnergyConsumptions
                .AsNoTracking()
                .Where(e => e.MeasurementTimestamp >= startDate && e.MeasurementTimestamp <= endDate);

            // Nullable projection so the aggregates return null instead of
            // throwing when the period contains no readings.
            var consumptionValues = readingsInPeriod.Select(e => (decimal?)e.PowerConsumptionKilowattHours);
            var totalConsumption = await consumptionValues.SumAsync() ?? 0m;
            var legacyConsumption = await readingsInPeriod
                .Where(e => e.IntervalEnd == null)
                .SumAsync(e => (decimal?)e.PowerConsumptionKilowattHours) ?? 0m;
            var avgConsumption = await consumptionValues.AverageAsync() ?? 0m;

            var peakRecord = await readingsInPeriod
                .OrderByDescending(e => e.PowerConsumptionKilowattHours)
                .Select(e => new { e.PowerConsumptionKilowattHours, e.MeasurementTimestamp })
                .FirstOrDefaultAsync();

            // Device breakdown. SmartHomeDevice is the mapped navigation; the
            // Device alias is [NotMapped] and cannot be translated to SQL.
            var deviceTotals = await readingsInPeriod
                .GroupBy(e => new
                {
                    e.SmartHomeDevice.DeviceFriendlyName,
                    e.SmartHomeDevice.UniqueDeviceIdentifier
                })
                .Select(g => new
                {
                    g.Key.DeviceFriendlyName,
                    g.Key.UniqueDeviceIdentifier,
                    Consumption = g.Sum(e => e.PowerConsumptionKilowattHours)
                })
                .ToListAsync();

            var deviceBreakdown = deviceTotals
                .Select(d => new DeviceConsumptionBreakdown
                {
                    DeviceId = d.UniqueDeviceIdentifier,
                    DeviceName = d.DeviceFriendlyName,
                    Consumption = d.Consumption,
                    Percentage = totalConsumption > 0 ? (d.Consumption / totalConsumption) * 100 : 0
                })
                .OrderByDescending(d => d.Consumption)
                .ToList();

            var summary = new EnergyConsumptionSummaryDto
            {
                TotalConsumption = totalConsumption,
                LegacyConsumption = legacyConsumption,
                AverageConsumption = avgConsumption,
                PeakConsumption = peakRecord?.PowerConsumptionKilowattHours ?? 0,
                PeakTime = peakRecord?.MeasurementTimestamp ?? DateTime.UtcNow,
                Period = new DatePeriod { From = startDate, To = endDate },
                Timestamp = DateTime.UtcNow,
                DeviceBreakdown = deviceBreakdown
            };

            _logger.LogInformation("Retrieved energy consumption summary for period {From} to {To}", startDate, endDate);

            return Ok(summary);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving energy consumption");
            return StatusCode(500, new { error = "Failed to retrieve energy consumption" });
        }
    }

    /// <summary>
    /// Get cost analysis for energy consumption
    /// </summary>
    /// <param name="from">Start date (optional, defaults to 30 days ago)</param>
    /// <param name="to">End date (optional, defaults to now)</param>
    /// <returns>Cost analysis with breakdown and suggestions</returns>
    /// <response code="200">Returns cost analysis</response>
    [HttpGet("cost")]
    [ProducesResponseType(typeof(EnergyCostAnalysisDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<EnergyCostAnalysisDto>> GetCostAnalysis(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null)
    {
        try
        {
            var startDate = from ?? DateTime.UtcNow.AddDays(-30);
            var endDate = to ?? DateTime.UtcNow;
            var costPerKwh = 0.12m; // Default rate

            // One row per day leaves the database, however many readings there are.
            // CostEstimate is a [NotMapped] alias of CalculatedCostAmount.
            var dailyCosts = await _context.EnergyConsumptions
                .Where(e => e.MeasurementTimestamp >= startDate && e.MeasurementTimestamp <= endDate)
                .GroupBy(e => e.MeasurementTimestamp.Date)
                .OrderBy(g => g.Key)
                .Select(g => new DailyCostBreakdown
                {
                    Date = g.Key,
                    Consumption = g.Sum(e => e.PowerConsumptionKilowattHours),
                    Cost = g.Sum(e => e.CalculatedCostAmount),
                    LegacyCost = g.Where(e => e.IntervalEnd == null).Sum(e => e.CalculatedCostAmount)
                })
                .ToListAsync(HttpContext.RequestAborted);

            var totalCost = dailyCosts.Sum(d => d.Cost);
            var totalConsumption = dailyCosts.Sum(d => d.Consumption);
            var avgCostPerKwh = totalConsumption != 0 ? totalCost / totalConsumption : costPerKwh;

            // Generate optimization suggestions
            var suggestions = new List<CostOptimizationSuggestion>
            {
                new CostOptimizationSuggestion
                {
                    Title = "Shift High-Power Usage",
                    Description = "Move energy-intensive tasks to off-peak hours (11 PM - 6 AM) to reduce costs",
                    EstimatedSavings = totalCost * 0.15m
                },
                new CostOptimizationSuggestion
                {
                    Title = "Optimize Thermostat Settings",
                    Description = "Adjust thermostat by 2°C to reduce heating/cooling costs",
                    EstimatedSavings = totalCost * 0.10m
                }
            };

            var analysis = new EnergyCostAnalysisDto
            {
                TotalCost = totalCost,
                LegacyCost = dailyCosts.Sum(d => d.LegacyCost),
                AverageCostPerKwh = avgCostPerKwh,
                DailyCosts = dailyCosts,
                Period = new DatePeriod { From = startDate, To = endDate },
                Suggestions = suggestions
            };

            _logger.LogInformation("Retrieved cost analysis for period {From} to {To}", startDate, endDate);

            return Ok(analysis);
        }
        catch (Exception) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving cost analysis");
            return StatusCode(500, new { error = "Failed to retrieve cost analysis" });
        }
    }

    /// <summary>
    /// Get energy usage forecast
    /// </summary>
    /// <remarks>
    /// Each hour is predicted from the average power of each device at that UTC hour of the day over the
    /// last seven days, added up over the devices. The energy of an interval is spread evenly over the
    /// time it covers. Time without intervals is unknown, not zero, and the hour in progress is left out.
    /// A device counts if its intervals cover at least 24 hours, and at least 75% of the time since the
    /// first one; <c>devicesLeftOut</c> is the number of other devices with intervals. If no device counts,
    /// <c>hasSufficientData</c> is false and there is no prediction. Legacy readings, which have no
    /// measured interval, are not used. All times are UTC.
    /// </remarks>
    /// <param name="hours">Number of hours to forecast (default: 24, max: 168)</param>
    /// <returns>Predicted energy usage</returns>
    /// <response code="200">Returns energy forecast</response>
    [HttpGet("forecast")]
    [ProducesResponseType(typeof(EnergyForecastDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<EnergyForecastDto>> GetEnergyForecast(
        [FromQuery] int hours = 24)
    {
        try
        {
            if (hours > 168) hours = 168; // Cap at 1 week
            if (hours < 1) hours = 24;

            var now = DateTime.UtcNow;
            var baselineEnd = now.Date.AddHours(now.Hour);
            var baselineStart = baselineEnd.AddDays(-7);

            // At most two rows for each device and hour: the intervals inside the hour together, and
            // the one that runs into a later hour. Intervals of a device never overlap.
            var usage = await _context.EnergyConsumptions
                .Where(e => e.MeasurementTimestamp > baselineStart - TelemetryInterval.MaxLength
                    && e.MeasurementTimestamp < baselineEnd && e.IntervalEnd > baselineStart)
                .GroupBy(e => new
                {
                    e.SmartHomeDeviceId,
                    e.MeasurementTimestamp.Date,
                    e.MeasurementTimestamp.Hour,
                    EndDate = e.IntervalEnd!.Value.Date,
                    EndHour = e.IntervalEnd.Value.Hour
                })
                .Select(g => new
                {
                    g.Key.SmartHomeDeviceId,
                    Start = g.Min(e => e.MeasurementTimestamp),
                    End = g.Max(e => e.IntervalEnd!.Value),
                    Energy = g.Sum(e => e.PowerConsumptionKilowattHours),
                    // Only for intervals inside one hour, where the date and hour cancel out.
                    Seconds = g.Sum(e => (e.IntervalEnd!.Value.Minute - e.MeasurementTimestamp.Minute) * 60
                        + e.IntervalEnd.Value.Second - e.MeasurementTimestamp.Second)
                })
                .ToListAsync(HttpContext.RequestAborted);

            var devices = usage
                .SelectMany(u => SplitByHour(u.Start, u.End, u.Seconds, u.Energy)
                    .Where(part => part.Hour >= baselineStart && part.Hour < baselineEnd)
                    .Select(part => (u.SmartHomeDeviceId, Part: part)))
                .GroupBy(u => u.SmartHomeDeviceId, u => u.Part)
                .ToList();
            var measuredDevices = devices
                .Where(parts => parts.Sum(p => p.CoveredTicks) >= Math.Max(MinimumCoveredTicks,
                    MinimumCoverage * (baselineEnd - parts.Min(p => p.Hour)).Ticks))
                .ToList();
            var hasSufficientData = measuredDevices.Count > 0;

            var forecast = new List<ForecastDataPoint>();
            if (hasSufficientData)
            {
                var predictedByHour = new decimal[24];
                foreach (var parts in measuredDevices)
                {
                    var average = parts.Sum(p => p.Energy) * TimeSpan.TicksPerHour / parts.Sum(p => p.CoveredTicks);
                    var byHour = parts.ToLookup(p => p.Hour.Hour);
                    for (var hour = 0; hour < 24; hour++)
                    {
                        var covered = byHour[hour].Sum(p => p.CoveredTicks);
                        predictedByHour[hour] += covered > 0
                            ? byHour[hour].Sum(p => p.Energy) * TimeSpan.TicksPerHour / covered
                            : average;
                    }
                }

                for (int i = 0; i < hours; i++)
                {
                    var timestamp = now.AddHours(i);
                    forecast.Add(new ForecastDataPoint
                    {
                        Timestamp = timestamp,
                        PredictedConsumption = predictedByHour[timestamp.Hour]
                    });
                }
            }

            var forecastDto = new EnergyForecastDto
            {
                HasSufficientData = hasSufficientData,
                Forecast = forecast,
                HoursAhead = hours,
                PredictedConsumption = hasSufficientData ? forecast.Sum(f => f.PredictedConsumption) : null,
                Method = "average-by-utc-hour",
                BaselinePeriod = new DatePeriod { From = baselineStart, To = baselineEnd },
                HoursWithReadings = devices.SelectMany(parts => parts).Select(p => p.Hour).Distinct().Count(),
                DevicesLeftOut = devices.Count - measuredDevices.Count,
                GeneratedAt = now
            };

            _logger.LogInformation("Generated {Hours}-hour energy forecast", hours);

            return Ok(forecastDto);
        }
        catch (Exception) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating energy forecast");
            return StatusCode(500, new { error = "Failed to generate forecast" });
        }
    }

    /// <summary>
    /// Shares energy out over the UTC hours from <paramref name="start"/> to <paramref name="end"/>
    /// </summary>
    /// <param name="start">Start of the first interval</param>
    /// <param name="end">End of the last interval</param>
    /// <param name="seconds">Time covered, if all of it is inside one hour</param>
    /// <param name="energy">Energy used, in kWh</param>
    private static IEnumerable<(DateTime Hour, long CoveredTicks, decimal Energy)> SplitByHour(
        DateTime start, DateTime end, int seconds, decimal energy)
    {
        var hour = start.Date.AddHours(start.Hour);
        if (end < hour.AddHours(1))
        {
            yield return (hour, seconds * TimeSpan.TicksPerSecond, energy);
            yield break;
        }

        for (; hour < end; hour = hour.AddHours(1))
        {
            var from = Math.Max(start.Ticks, hour.Ticks);
            var to = Math.Min(end.Ticks, hour.AddHours(1).Ticks);
            yield return (hour, to - from, energy * (to - from) / (end - start).Ticks);
        }
    }
}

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
    // A forecast needs a day of hours with readings, and readings in most hours since
    // the first. Rarer readings hold the energy of more than their own hour.
    private const int MinimumHoursWithReadings = 24;
    private const double MinimumHourCoverage = 0.75;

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
    /// Each hour is predicted as the average energy used at that UTC hour of the day over the last
    /// seven days. Hours without readings are unknown, not zero, and the hour in progress is left out.
    /// With readings in fewer than 24 hours, or in less than 75% of the hours since the first one,
    /// <c>hasSufficientData</c> is false and there is no prediction. All times are UTC.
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

            // Adding up each hour first makes the result independent of how often devices report.
            var hourlyTotals = await _context.EnergyConsumptions
                .Where(e => e.MeasurementTimestamp >= baselineStart && e.MeasurementTimestamp < baselineEnd)
                .GroupBy(e => new { e.MeasurementTimestamp.Date, e.MeasurementTimestamp.Hour })
                .Select(g => new
                {
                    g.Key.Date,
                    g.Key.Hour,
                    Consumption = g.Sum(e => e.PowerConsumptionKilowattHours)
                })
                .ToListAsync(HttpContext.RequestAborted);

            var hasSufficientData = hourlyTotals.Count >= MinimumHoursWithReadings
                && hourlyTotals.Count >= MinimumHourCoverage
                    * (baselineEnd - hourlyTotals.Min(h => h.Date.AddHours(h.Hour))).TotalHours;

            var forecast = new List<ForecastDataPoint>();
            if (hasSufficientData)
            {
                var overallAverage = hourlyTotals.Average(h => h.Consumption);
                var averageByHour = hourlyTotals
                    .GroupBy(h => h.Hour)
                    .ToDictionary(g => g.Key, g => g.Average(h => h.Consumption));

                for (int i = 0; i < hours; i++)
                {
                    var timestamp = now.AddHours(i);
                    forecast.Add(new ForecastDataPoint
                    {
                        Timestamp = timestamp,
                        PredictedConsumption = averageByHour.GetValueOrDefault(timestamp.Hour, overallAverage)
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
                HoursWithReadings = hourlyTotals.Count,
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
}

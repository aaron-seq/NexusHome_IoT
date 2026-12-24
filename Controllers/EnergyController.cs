using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Configuration;
using NexusHome.IoT.Infrastructure.Data;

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

    // Room for a leap year in which the clocks change.
    private static readonly TimeSpan MaxCostPeriod = TimeSpan.FromDays(367);

    // These make power or store it, so no total includes them.
    private static readonly DeviceCategory[] Producers = [DeviceCategory.SolarPanelSystem, DeviceCategory.SolarInverterUnit];
    private static readonly DeviceCategory[] MakesOrStoresPower = [.. Producers, DeviceCategory.BatteryStorageSystem];

    // A meter measures what the other devices use a second time.
    private static readonly DeviceCategory[] NotUse = [.. MakesOrStoresPower, DeviceCategory.ElectricityMeterDevice];

    private readonly SmartHomeDbContext _context;
    private readonly EnergyPriceSettings _price;
    private readonly ILogger<EnergyController> _logger;

    public EnergyController(
        SmartHomeDbContext context, IOptions<EnergyPriceSettings> price, ILogger<EnergyController> logger)
    {
        _context = context;
        _price = price.Value;
        _logger = logger;
    }

    /// <summary>
    /// Get total energy consumption summary for a period
    /// </summary>
    /// <remarks>
    /// What solar panels and inverters made is in <c>production</c>, and what went through home batteries in
    /// <c>batteries</c>. Nothing else in the summary includes them.
    /// </remarks>
    /// <param name="from">Start date (optional, defaults to 30 days ago)</param>
    /// <param name="to">End date, exclusive: a reading that starts then is left out (optional, defaults to now)</param>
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
                .Where(e => e.MeasurementTimestamp >= startDate && e.MeasurementTimestamp < endDate);

            // ponytail: up to two rows for each device and hour, so a report over years reads many.
            // Working it out in SQL needs a covered time that both providers can calculate.
            var measuredHours = (await ReadMeasuredHoursAsync(
                    readingsInPeriod.Where(e => !MakesOrStoresPower.Contains(e.SmartHomeDevice.DeviceType))))
                .GroupBy(part => (part.DeviceId, part.Hour))
                .Select(parts => (parts.Key.Hour, CoveredTicks: parts.Sum(p => p.CoveredTicks), Energy: parts.Sum(p => p.Energy)))
                .Where(hour => hour.CoveredTicks > 0)
                .ToList();
            var coveredTicks = measuredHours.Sum(hour => hour.CoveredTicks);
            var peak = measuredHours
                .Select(hour => new { hour.Hour, Consumption = hour.Energy * TimeSpan.TicksPerHour / hour.CoveredTicks })
                .OrderBy(hour => hour.Hour) // The first of several equal hours, not the one that the database reads first.
                .MaxBy(hour => hour.Consumption);

            // At most two rows for each device, legacy readings apart. SmartHomeDevice is the mapped
            // navigation; the Device alias is [NotMapped] and cannot be translated to SQL.
            var deviceTotals = await readingsInPeriod
                .GroupBy(e => new
                {
                    e.SmartHomeDevice.DeviceFriendlyName,
                    e.SmartHomeDevice.UniqueDeviceIdentifier,
                    e.SmartHomeDevice.DeviceType,
                    IsLegacy = e.IntervalEnd == null
                })
                .Select(g => new
                {
                    g.Key.DeviceFriendlyName,
                    g.Key.UniqueDeviceIdentifier,
                    g.Key.DeviceType,
                    g.Key.IsLegacy,
                    Energy = g.Sum(e => e.PowerConsumptionKilowattHours)
                })
                .ToListAsync();
            var devices = deviceTotals
                .GroupBy(d => (d.UniqueDeviceIdentifier, d.DeviceFriendlyName, d.DeviceType))
                .Select(d => new
                {
                    Id = d.Key.UniqueDeviceIdentifier,
                    Name = d.Key.DeviceFriendlyName,
                    Type = d.Key.DeviceType,
                    Energy = d.Sum(part => part.Energy),
                    LegacyEnergy = d.Where(part => part.IsLegacy).Sum(part => part.Energy)
                })
                .OrderByDescending(d => d.Energy).ThenBy(d => d.Id)
                .ToList();
            var consumers = devices.Where(d => !MakesOrStoresPower.Contains(d.Type)).ToList();
            var totalConsumption = consumers.Sum(d => d.Energy);

            var summary = new EnergyConsumptionSummaryDto
            {
                TotalConsumption = totalConsumption,
                LegacyConsumption = consumers.Sum(d => d.LegacyEnergy),
                AverageConsumption = coveredTicks > 0
                    ? measuredHours.Sum(hour => hour.Energy) * TimeSpan.TicksPerHour / coveredTicks
                    : null,
                PeakConsumption = peak?.Consumption,
                PeakTime = peak?.Hour,
                Period = new DatePeriod { From = startDate, To = endDate },
                Timestamp = DateTime.UtcNow,
                DeviceBreakdown = consumers
                    .Select(d => new DeviceConsumptionBreakdown
                    {
                        DeviceId = d.Id,
                        DeviceName = d.Name,
                        IsMeter = d.Type == DeviceCategory.ElectricityMeterDevice,
                        Consumption = d.Energy,
                        Percentage = totalConsumption > 0 ? (d.Energy / totalConsumption) * 100 : 0
                    })
                    .ToList(),
                Production = Apart(Producers),
                Batteries = Apart([DeviceCategory.BatteryStorageSystem])
            };

            List<DeviceEnergyDto> Apart(DeviceCategory[] types) => devices
                .Where(d => types.Contains(d.Type))
                .Select(d => new DeviceEnergyDto { DeviceId = d.Id, DeviceName = d.Name, Energy = d.Energy, LegacyEnergy = d.LegacyEnergy })
                .ToList();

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
    /// Get the total cost of a period, and the energy and cost of each day
    /// </summary>
    /// <remarks>
    /// Costs are the energy times the price that is set now, whenever the energy was used. Without a price,
    /// <c>currency</c>, <c>pricePerKwh</c> and all costs are missing. <c>dailyCosts</c> has a row for each day
    /// with readings, and a reading counts on the day when it starts. A day runs from midnight to midnight in
    /// <c>timeZone</c>, so it has 23 or 25 hours when the clocks change. Solar panels, inverters and batteries
    /// are left out.
    /// </remarks>
    /// <param name="from">Start date (optional, defaults to 30 days ago)</param>
    /// <param name="to">End date, exclusive: a reading that starts then is left out (optional, defaults to now). At most 367 days after the start</param>
    /// <param name="timeZone">IANA name of the time zone of the days, such as Asia/Kolkata (optional, defaults to UTC)</param>
    /// <returns>Total cost, and energy and cost of each day</returns>
    /// <response code="200">Returns the costs</response>
    /// <response code="400">Unknown time zone, or a period that is too long</response>
    [HttpGet("cost")]
    [ProducesResponseType(typeof(EnergyCostAnalysisDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<EnergyCostAnalysisDto>> GetCostAnalysis(
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] string? timeZone = null)
    {
        var startDate = from ?? DateTime.UtcNow.AddDays(-30);
        var endDate = to ?? DateTime.UtcNow;
        if (endDate - startDate > MaxCostPeriod)
        {
            ModelState.AddModelError(nameof(from), $"The period can be at most {MaxCostPeriod.Days} days long.");
            return ValidationProblem(ModelState);
        }

        // An empty value arrives as null, like a missing one.
        if (!TryFindTimeZone(timeZone ?? (Request.Query.ContainsKey(nameof(timeZone)) ? "" : "UTC"), out var zone))
        {
            ModelState.AddModelError(nameof(timeZone), "The time zone must be an IANA name such as Asia/Kolkata.");
            return ValidationProblem(ModelState);
        }

        try
        {
            // At most 96 rows for each day, legacy readings and electricity meters apart, leave the database, however many
            // readings there are. Every zone is now a multiple of 15 minutes from UTC, so a quarter of an hour is
            // never part of two local days. The device type must be in the key: EF would read all readings again
            // for each group if a sum used it.
            var quarters = await _context.EnergyConsumptions
                .Where(e => e.MeasurementTimestamp >= startDate && e.MeasurementTimestamp < endDate
                    && !MakesOrStoresPower.Contains(e.SmartHomeDevice.DeviceType))
                .GroupBy(e => new
                {
                    e.MeasurementTimestamp.Date,
                    e.MeasurementTimestamp.Hour,
                    Quarter = e.MeasurementTimestamp.Minute / 15,
                    IsLegacy = e.IntervalEnd == null,
                    IsMeter = e.SmartHomeDevice.DeviceType == DeviceCategory.ElectricityMeterDevice
                })
                .Select(g => new
                {
                    g.Key.Date,
                    g.Key.Hour,
                    g.Key.Quarter,
                    g.Key.IsLegacy,
                    g.Key.IsMeter,
                    Consumption = g.Sum(e => e.PowerConsumptionKilowattHours)
                })
                .ToListAsync(HttpContext.RequestAborted);

            var analysis = new EnergyCostAnalysisDto
            {
                Currency = _price.PerKwh == null ? null : _price.Currency!.ToUpperInvariant(),
                PricePerKwh = _price.PerKwh,
                TotalCost = quarters.Sum(q => q.Consumption) * _price.PerKwh,
                LegacyCost = quarters.Where(q => q.IsLegacy).Sum(q => q.Consumption) * _price.PerKwh,
                DailyCosts = quarters
                    .GroupBy(q => DateOnly.FromDateTime(
                        TimeZoneInfo.ConvertTimeFromUtc(q.Date.AddMinutes(q.Hour * 60 + q.Quarter * 15), zone)))
                    .OrderBy(day => day.Key)
                    .Select(day => new DailyCostBreakdown
                    {
                        Date = day.Key,
                        Consumption = day.Sum(q => q.Consumption),
                        Cost = day.Sum(q => q.Consumption) * _price.PerKwh,
                        LegacyCost = day.Where(q => q.IsLegacy).Sum(q => q.Consumption) * _price.PerKwh,
                        MeterConsumption = day.Where(q => q.IsMeter).Sum(q => q.Consumption),
                        MeterCost = day.Where(q => q.IsMeter).Sum(q => q.Consumption) * _price.PerKwh
                    })
                    .ToList(),
                Period = new DatePeriod { From = startDate, To = endDate }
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
    /// measured interval, are not used. Electricity meters, which measure what the other devices use a
    /// second time, solar panels, inverters and batteries are not used either. All times are UTC.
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

            var usage = await ReadMeasuredHoursAsync(
                _context.EnergyConsumptions
                    .Where(e => e.MeasurementTimestamp > baselineStart - TelemetryInterval.MaxLength
                        && e.MeasurementTimestamp < baselineEnd && e.IntervalEnd > baselineStart
                        && !NotUse.Contains(e.SmartHomeDevice.DeviceType)),
                HttpContext.RequestAborted);

            var devices = usage
                .Where(part => part.Hour >= baselineStart && part.Hour < baselineEnd)
                .GroupBy(part => part.DeviceId)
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
    /// Finds a time zone by its IANA name or an alias of it. On Linux .NET reads the file of that name, so
    /// every name from a request must go through here.
    /// </summary>
    private static bool TryFindTimeZone(string name, [NotNullWhen(true)] out TimeZoneInfo? zone)
    {
        zone = null;
        if (name.Length > 64 || !Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_+-]*(/[A-Za-z0-9_+-]+){0,2}\z"))
        {
            return false;
        }

        // Chrome still uses old names such as Asia/Calcutta, and Ubuntu keeps those in a package of their own.
        // Without it, a zone that Windows counts as the same one takes its place.
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(name, out zone) && TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windowsId))
        {
            zone = TimeZoneInfo.GetSystemTimeZones()
                .FirstOrDefault(other => TimeZoneInfo.TryConvertIanaIdToWindowsId(other.Id, out var otherId) && otherId == windowsId);
        }

        return zone != null;
    }

    /// <summary>
    /// The energy that each device used in each UTC hour, and how much of that hour was measured.
    /// The same device and hour can appear twice. Legacy readings are left out.
    /// </summary>
    private static async Task<List<(int DeviceId, DateTime Hour, long CoveredTicks, decimal Energy)>> ReadMeasuredHoursAsync(
        IQueryable<DeviceEnergyConsumption> readings, CancellationToken cancellationToken = default)
    {
        // At most two rows for each device and hour: the intervals inside the hour together, and
        // the one that runs into a later hour. Intervals of a device never overlap.
        var usage = await readings
            .Where(e => e.IntervalEnd != null)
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
            .ToListAsync(cancellationToken);

        return usage
            .SelectMany(u => SplitByHour(u.Start, u.End, u.Seconds, u.Energy)
                .Select(part => (u.SmartHomeDeviceId, part.Hour, part.CoveredTicks, part.Energy)))
            .ToList();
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

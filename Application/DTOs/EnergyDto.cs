namespace NexusHome.IoT.Application.DTOs;

/// <summary>
/// Summary of energy consumption over a period
/// </summary>
public class EnergyConsumptionSummaryDto
{
    public decimal TotalConsumption { get; set; }

    /// <summary>
    /// The part of the total from legacy readings, which have no measured period. It is
    /// usually too high, because each was counted as an hour.
    /// </summary>
    public decimal LegacyConsumption { get; set; }

    /// <summary>
    /// What a device used per hour, in kWh, on average over the time that was measured.
    /// Missing if the period has no measured readings.
    /// </summary>
    public decimal? AverageConsumption { get; set; }

    /// <summary>
    /// The most that one device used per measured hour, in kWh, within a UTC hour.
    /// Missing if the period has no measured readings.
    /// </summary>
    public decimal? PeakConsumption { get; set; }

    /// <summary>
    /// UTC start of the hour with the peak
    /// </summary>
    public DateTime? PeakTime { get; set; }

    public DatePeriod Period { get; set; } = new();

    public DateTime Timestamp { get; set; }

    public List<DeviceConsumptionBreakdown> DeviceBreakdown { get; set; } = new();

    /// <summary>
    /// What each solar panel system and inverter made. An inverter passes on what its panels
    /// make, so the two do not add up.
    /// </summary>
    public List<DeviceEnergyDto> Production { get; set; } = new();

    /// <summary>
    /// What went through each home battery. A reading does not say whether the battery took the
    /// energy in or gave it back, so both are in one number.
    /// </summary>
    public List<DeviceEnergyDto> Batteries { get; set; } = new();
}

/// <summary>
/// Energy of a device that is not use
/// </summary>
public class DeviceEnergyDto
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>
    /// Energy in kWh
    /// </summary>
    public decimal Energy { get; set; }

    /// <summary>
    /// The part from legacy readings, which have no measured period. It is usually too high.
    /// </summary>
    public decimal LegacyEnergy { get; set; }
}

/// <summary>
/// Date period for energy queries
/// </summary>
public class DatePeriod
{
    public DateTime From { get; set; }
    public DateTime To { get; set; }
}

/// <summary>
/// Energy consumption breakdown by device
/// </summary>
public class DeviceConsumptionBreakdown
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>
    /// An electricity meter, which measures what the other devices use a second time
    /// </summary>
    public bool IsMeter { get; set; }

    public decimal Consumption { get; set; }
    public decimal Percentage { get; set; }
}

/// <summary>
/// Costs over a period. Without a price, the currency, the price and all costs are missing.
/// </summary>
public class EnergyCostAnalysisDto
{
    /// <summary>
    /// ISO 4217 code of the currency of all costs, such as EUR
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// The price that is set now. It counts for the whole period.
    /// </summary>
    public decimal? PricePerKwh { get; set; }

    public decimal? TotalCost { get; set; }

    /// <summary>
    /// The part of the total from legacy readings, which have no measured period. It is
    /// usually too high, because each was counted as an hour.
    /// </summary>
    public decimal? LegacyCost { get; set; }

    /// <summary>
    /// A row for each day with readings, the oldest first
    /// </summary>
    public List<DailyCostBreakdown> DailyCosts { get; set; } = new();

    public DatePeriod Period { get; set; } = new();
}

/// <summary>
/// Energy and cost of one day
/// </summary>
public class DailyCostBreakdown
{
    /// <summary>
    /// The day in the requested time zone
    /// </summary>
    public DateOnly Date { get; set; }

    /// <summary>
    /// Energy in kWh
    /// </summary>
    public decimal Consumption { get; set; }

    public decimal? Cost { get; set; }

    /// <summary>
    /// The part of the cost from legacy readings, which have no measured period
    /// </summary>
    public decimal? LegacyCost { get; set; }

    /// <summary>
    /// The part of the consumption from electricity meters, which measure what the other devices use a second time
    /// </summary>
    public decimal MeterConsumption { get; set; }

    /// <summary>
    /// The part of the cost from electricity meters
    /// </summary>
    public decimal? MeterCost { get; set; }
}

/// <summary>
/// Energy usage forecast
/// </summary>
public class EnergyForecastDto
{
    /// <summary>
    /// False when there is too little recent history to predict from
    /// </summary>
    public bool HasSufficientData { get; set; }

    /// <summary>
    /// Empty without sufficient data
    /// </summary>
    public List<ForecastDataPoint> Forecast { get; set; } = new();

    public int HoursAhead { get; set; }

    /// <summary>
    /// Total for all hours, or null without sufficient data
    /// </summary>
    public decimal? PredictedConsumption { get; set; }

    /// <summary>
    /// How the prediction is made
    /// </summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>
    /// Whole UTC hours that the prediction is based on
    /// </summary>
    public DatePeriod BaselinePeriod { get; set; } = new();

    /// <summary>
    /// How many hours of the baseline period any device measured, at least in part
    /// </summary>
    public int HoursWithReadings { get; set; }

    /// <summary>
    /// How many devices with measured intervals in the baseline period are not in the
    /// prediction, because the intervals cover too little of the time
    /// </summary>
    public int DevicesLeftOut { get; set; }

    public DateTime GeneratedAt { get; set; }
}

/// <summary>
/// Single forecast data point
/// </summary>
public class ForecastDataPoint
{
    public DateTime Timestamp { get; set; }
    public decimal PredictedConsumption { get; set; }
}

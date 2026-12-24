using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Configuration;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.Infrastructure.Services;

/// <summary>
/// Once a day, combines the old readings of each device into hourly ones, if the owner turned it on.
/// </summary>
/// <remarks>
/// Measured intervals that follow each other without a gap inside one UTC hour become one interval.
/// It stays in the same table, so reports need not know about it, and it still overlaps a repeated
/// interval but not one that arrives late for a gap.
/// </remarks>
public sealed class EnergyRetentionService(
    IServiceScopeFactory scopes,
    IOptions<EnergyRetentionSettings> options,
    TimeProvider clock,
    ILogger<EnergyRetentionService> logger) : BackgroundService
{
    // While SQLite is locked, a request that wants to write looks again every 150 ms. The pause
    // is longer, so that it always finds one.
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(200);

    // Others wait for the end of a transaction before they write, so it must not take many seconds,
    // also on a slow computer. A day with more readings than this takes one for each hour.
    private const int MaxReadings = 5000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.RawReadingDays is not { } days)
        {
            return;
        }

        // SQLite answers without waiting, which would hold up the start.
        await Task.Yield();
        while (true)
        {
            try
            {
                await CombineAsync(StartOfHour(clock.GetUtcNow().UtcDateTime.AddDays(-days)), stoppingToken);
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Energy retention stopped early and tries again in a day");
            }

            await Task.Delay(TimeSpan.FromDays(1), clock, stoppingToken);
        }
    }

    private async Task CombineAsync(DateTime cutoff, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        // The in-memory provider has no transactions, and loses its readings anyway. A database
        // that is not upgraded is read-only on SQLite, and shows in the readiness check.
        if (!context.Database.IsRelational() || (await context.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
        {
            return;
        }

        var started = clock.GetTimestamp();
        int deleted = 0, kept = 0, failed = 0;
        void Count(List<List<DeviceEnergyConsumption>> runs)
        {
            kept += runs.Count;
            deleted += runs.Sum(run => run.Count - 1);
        }

        foreach (var deviceId in await context.SmartDevices.Select(device => device.Id).ToListAsync(cancellationToken))
        {
            IQueryable<DeviceEnergyConsumption> Readings(DateTime from, DateTime to) => context.EnergyConsumptions
                .Where(e => e.SmartHomeDeviceId == deviceId
                    && e.MeasurementTimestamp >= from && e.MeasurementTimestamp < to && e.MeasurementTimestamp < cutoff);

            // ponytail: each pass counts all old readings, and then looks at every day that has an hour with more
            // than one. If intervals leave gaps or run across the hour, that is each old day of the device again.
            // Remember how far it got if that takes long.
            var days = await context.EnergyConsumptions
                .Where(e => e.SmartHomeDeviceId == deviceId && e.MeasurementTimestamp < cutoff)
                .GroupBy(e => new { e.MeasurementTimestamp.Date, e.MeasurementTimestamp.Hour })
                .Where(hour => hour.Count() > 1)
                .Select(hour => hour.Key.Date)
                .Distinct()
                .OrderBy(day => day)
                .ToListAsync(cancellationToken);
            foreach (var day in days)
            {
                try
                {
                    // Only what shows whether readings belong together. Usually there is nothing to combine.
                    var runs = await FindRunsAsync(context, Readings(day, day.AddDays(1)).Select(e => new DeviceEnergyConsumption
                    {
                        MeasurementTimestamp = e.MeasurementTimestamp,
                        IntervalEnd = e.IntervalEnd,
                        EnergySource = e.EnergySource,
                        AppliedTariffRate = e.AppliedTariffRate,
                        PowerQualityIndicator = e.PowerQualityIndicator
                    }), cancellationToken);
                    if (options.Value.DryRun)
                    {
                        Count(runs);
                    }
                    else if (runs.Count > 0)
                    {
                        var length = TimeSpan.FromHours(runs.Sum(run => run.Count) > MaxReadings ? 1 : 24);
                        for (var from = day; from < day.AddDays(1); from += length)
                        {
                            if (from > day)
                            {
                                await Task.Delay(Pause, cancellationToken);
                            }

                            Count(await CombineBatchAsync(context, deviceId, Readings(from, from + length), cancellationToken));
                        }
                    }
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    logger.LogError(exception,
                        "Energy retention could not combine all readings of device {DeviceId} on {Day:yyyy-MM-dd}", deviceId, day);
                }

                await Task.Delay(Pause, cancellationToken);
            }
        }

        if (options.Value.DryRun)
        {
            logger.LogInformation("Energy retention dry run finished: would add {Deleted} readings from before {Cutoff:u} " +
                "to {Kept} others and delete them. Nothing was changed", deleted, cutoff, kept);
        }
        else
        {
            logger.LogInformation("Energy retention finished: added {Deleted} readings from before {Cutoff:u} to {Kept} others " +
                "and deleted them, in {Elapsed}. {Failed} days failed", deleted, cutoff, kept, clock.GetElapsedTime(started), failed);
        }
    }

    /// <summary>
    /// Combines readings of one device in one transaction, or changes nothing
    /// </summary>
    private static Task<List<List<DeviceEnergyConsumption>>> CombineBatchAsync(SmartHomeDbContext context, int deviceId,
        IQueryable<DeviceEnergyConsumption> readings, CancellationToken cancellationToken) =>
        // SQL Server connections retry, which needs the whole transaction in one block.
        context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            await context.LockDeviceAsync(deviceId, cancellationToken);
            // Read again under the lock, because a late interval or another worker can have come first.
            var runs = await FindRunsAsync(context, readings, cancellationToken);
            var before = await ReadTotalsAsync(readings, cancellationToken);
            foreach (var run in runs)
            {
                Combine(run);
                context.RemoveRange(run.Skip(1));
            }

            await context.SaveChangesAsync(cancellationToken);
            var after = await ReadTotalsAsync(readings, cancellationToken);
            if (before.Count != after.Count || !before.Zip(after).All(pair => Same(pair.First, pair.Second)))
            {
                throw new InvalidOperationException("The combined readings do not add up to the same energy and cost.");
            }

            await transaction.CommitAsync(cancellationToken);
            return runs;
        });

    /// <summary>
    /// The readings that become one, for each group of two or more
    /// </summary>
    private static async Task<List<List<DeviceEnergyConsumption>>> FindRunsAsync(SmartHomeDbContext context,
        IQueryable<DeviceEnergyConsumption> readings, CancellationToken cancellationToken)
    {
        context.ChangeTracker.Clear();
        var runs = new List<List<DeviceEnergyConsumption>>();
        foreach (var reading in (await readings.ToListAsync(cancellationToken))
            .OrderBy(e => e.IntervalEnd == null).ThenBy(e => e.MeasurementTimestamp))
        {
            if (runs.Count > 0 && Continues(runs[^1], reading))
            {
                runs[^1].Add(reading);
            }
            else
            {
                runs.Add([reading]);
            }
        }

        return runs.Where(run => run.Count > 1).ToList();
    }

    // ponytail: a device that leaves a gap after every reading keeps them all. Combining those
    // needs a column for the measured time, and then a late interval for a gap is refused.
    private static bool Continues(List<DeviceEnergyConsumption> run, DeviceEnergyConsumption next)
    {
        var first = run[0];
        var hourEnd = StartOfHour(first.MeasurementTimestamp).AddHours(1);
        return next.MeasurementTimestamp < hourEnd
            && (first.EnergySource, first.AppliedTariffRate, first.PowerQualityIndicator)
                == (next.EnergySource, next.AppliedTariffRate, next.PowerQualityIndicator)
            && (first.IntervalEnd == null
                ? next.IntervalEnd == null
                : run[^1].IntervalEnd == next.MeasurementTimestamp && next.IntervalEnd <= hourEnd);
    }

    /// <summary>
    /// Makes the first reading stand for all of them
    /// </summary>
    private static void Combine(List<DeviceEnergyConsumption> run)
    {
        var first = run[0];
        (first.IntervalEnd, first.PowerConsumptionKilowattHours, first.CalculatedCostAmount, first.CarbonFootprintGrams,
            first.VoltageReading, first.CurrentReading, first.FrequencyReading, first.PowerFactorReading) =
            (run[^1].IntervalEnd, run.Sum(e => e.PowerConsumptionKilowattHours), run.Sum(e => e.CalculatedCostAmount),
                run.Sum(e => e.CarbonFootprintGrams), Average(e => e.VoltageReading), Average(e => e.CurrentReading),
                Average(e => e.FrequencyReading), Average(e => e.PowerFactorReading));

        decimal Average(Func<DeviceEnergyConsumption, decimal> value) =>
            run.Sum(e => value(e) * Weight(e)) / run.Sum(Weight);

        // A legacy reading does not say how long it lasted.
        static decimal Weight(DeviceEnergyConsumption reading) =>
            reading.IntervalEnd is { } end ? (end - reading.MeasurementTimestamp).Ticks : 1;
    }

    private static async Task<List<(bool IsLegacy, decimal Energy, decimal Cost)>> ReadTotalsAsync(
        IQueryable<DeviceEnergyConsumption> readings, CancellationToken cancellationToken) =>
        (await readings
            .GroupBy(e => e.IntervalEnd == null)
            .Select(g => new
            {
                IsLegacy = g.Key,
                Energy = g.Sum(e => e.PowerConsumptionKilowattHours),
                Cost = g.Sum(e => e.CalculatedCostAmount)
            })
            .ToListAsync(cancellationToken))
        .Select(total => (total.IsLegacy, total.Energy, total.Cost))
        .OrderBy(total => total.IsLegacy)
        .ToList();

    private static bool Same((bool IsLegacy, decimal Energy, decimal Cost) before, (bool IsLegacy, decimal Energy, decimal Cost) after)
    {
        return before.IsLegacy == after.IsLegacy && Equal(before.Energy, after.Energy) && Equal(before.Cost, after.Cost);

        // SQL Server adds decimals exactly. SQLite adds floating-point numbers, where the order matters a little.
        static bool Equal(decimal a, decimal b) => Math.Abs(a - b) <= 0.000000001m * (1 + Math.Abs(a));
    }

    private static DateTime StartOfHour(DateTime time) => time.AddTicks(-(time.Ticks % TimeSpan.TicksPerHour));
}

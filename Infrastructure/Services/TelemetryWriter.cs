using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.Infrastructure.Services;

/// <summary>
/// Saves what devices report. The API, the device manager and the simulated
/// readings all use it, so energy and cost are worked out in one place.
/// </summary>
public static class TelemetryWriter
{
    private const decimal CostPerKwh = 0.12m;

    /// <summary>
    /// Saves the current power and, if the telemetry has a measured interval, its
    /// energy. Sending the same interval again does not count it twice.
    /// </summary>
    /// <param name="context">Holds <paramref name="device"/>; its other changes are saved too</param>
    /// <param name="device">The device that reported</param>
    /// <param name="telemetry">Validated telemetry</param>
    /// <returns>False, with nothing saved, if the interval overlaps a different one of this device</returns>
    public static async Task<bool> SaveTelemetryAsync(
        this SmartHomeDbContext context, SmartHomeDevice device, DeviceTelemetryRequest telemetry)
    {
        device.CurrentPowerConsumption = telemetry.PowerConsumption ?? device.CurrentPowerConsumption;
        if (telemetry.Interval is not { } interval)
        {
            // Power at one moment says nothing about energy.
            await context.SaveChangesAsync();
            return true;
        }

        var start = interval.Start!.Value.ToUniversalTime();
        var end = interval.End!.Value.ToUniversalTime();
        // Rounded as stored, so that a retry compares equal.
        var energy = Math.Round(interval.AverageWatts!.Value / 1000m * (end - start).Ticks / TimeSpan.TicksPerHour, 10);
        var reading = new DeviceEnergyConsumption
        {
            SmartHomeDeviceId = device.Id,
            MeasurementTimestamp = start,
            IntervalEnd = end,
            PowerConsumptionKilowattHours = energy,
            CostEstimate = energy * CostPerKwh,
            VoltageReading = telemetry.Voltage ?? 220m,
            CurrentReading = telemetry.Current ?? 0m,
            FrequencyReading = telemetry.Frequency ?? 50m,
            PowerFactorReading = telemetry.PowerFactor ?? 0.95m
        };

        // SQL Server connections retry, which needs the whole transaction in one block.
        return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // The in-memory provider has no transactions.
            await using var transaction = context.Database.IsRelational()
                ? await context.Database.BeginTransactionAsync()
                : null;
            if (transaction != null)
            {
                // Reports sent together are checked one after the other. The unique index
                // alone would accept different starts.
                await context.LockDeviceAsync(device.Id);
            }

            // Stored intervals never overlap, so only the last one that starts before this end can be in the way.
            var last = await context.EnergyConsumptions.AsNoTracking()
                .Where(e => e.SmartHomeDeviceId == device.Id && e.IntervalEnd != null && e.MeasurementTimestamp < end)
                .OrderByDescending(e => e.MeasurementTimestamp)
                .FirstOrDefaultAsync();
            if (last == null || last.IntervalEnd <= start)
            {
                context.EnergyConsumptions.Add(reading);
            }
            else if (last.MeasurementTimestamp != start || last.IntervalEnd != end
                || last.PowerConsumptionKilowattHours != energy)
            {
                return false;
            }

            await context.SaveChangesAsync(acceptAllChangesOnSuccess: false);
            if (transaction != null)
            {
                await transaction.CommitAsync();
            }

            context.ChangeTracker.AcceptAllChanges();
            return true;
        });
    }

    /// <summary>
    /// Keeps others from changing the readings of a device until the transaction ends
    /// </summary>
    internal static Task LockDeviceAsync(
        this SmartHomeDbContext context, int deviceId, CancellationToken cancellationToken = default) =>
        context.SmartDevices.Where(d => d.Id == deviceId)
            .ExecuteUpdateAsync(row => row.SetProperty(d => d.IsActive, d => d.IsActive), cancellationToken);
}

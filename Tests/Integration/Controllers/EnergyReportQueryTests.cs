using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NexusHome.IoT.Controllers;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Configuration;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;
using Xunit.Abstractions;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Runs the energy reports against real databases, because the in-memory
/// provider cannot show whether a query translates to SQL. SQL Server runs only
/// when <c>TEST_SQLSERVER_CONNECTION</c> is set, as it is in CI.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "EnergyController")]
[Collection(nameof(EnergyReportQueryTests))]
public sealed class EnergyReportQueryTests(ITestOutputHelper output)
{
    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task CostReport_AddsUpEachDayAcrossDevices(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var day = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.AddAsync(
            Reading(database.Heater, day.AddDays(2).AddHours(9), 0.5m),
            // Midnight belongs to the day that starts.
            Reading(database.Lamp, day.AddDays(1), 0.2m),
            Reading(database.Lamp, day.AddDays(1).AddTicks(-1), 0.1m),
            Reading(database.Heater, day.AddHours(5), 1.2345m),
            Reading(database.Heater, day.AddHours(6), 1m),
            Reading(database.Lamp, day.AddTicks(-1), 50m),
            Reading(database.Lamp, day.AddDays(3).AddTicks(1), 50m));

        var report = Json(await database.Controller().GetCostAnalysis(day, day.AddDays(3)));

        using var all = new AssertionScope();
        report["dailyCosts"]!.AsArray()
            .Select(d => (d!["date"]!.GetValue<string>(), (decimal)d["consumption"]!, (decimal)d["cost"]!))
            .Should().Equal(
                ("2026-03-01", 2.3345m, 0.28014m),
                ("2026-03-02", 0.2m, 0.024m),
                ("2026-03-03", 0.5m, 0.06m));
        ((decimal)report["totalCost"]!).Should().Be(0.36414m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task CostReport_WithoutReadings_CostsNothing(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);

        var report = Json(await database.Controller().GetCostAnalysis());

        using var all = new AssertionScope();
        report["dailyCosts"]!.AsArray().Should().BeEmpty();
        ((decimal)report["totalCost"]!).Should().Be(0m);
        ((decimal)report["pricePerKwh"]!).Should().Be(0.12m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task CostReport_Over100kReadings_ReadsAtMostOneRowPerQuarterHour(string provider)
    {
        const int days = 30;
        await using var database = await TestDatabase.CreateAsync(provider);
        var start = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.AddAsync(Enumerable.Range(0, 1000)
            .Select(i => Reading(database.Heater, start.AddMinutes(i * 43), 0.5m))
            .ToArray());
        await database.RepeatReadingsAsync(100);
        (await database.Context.EnergyConsumptions.CountAsync()).Should().Be(100_000);
        // Compiles the query, so the measurement shows only the work per request.
        await database.Controller().GetCostAnalysis(start.AddYears(-1), start.AddYears(-1));
        database.Reads.Clear();

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var elapsed = Stopwatch.StartNew();
        var result = await database.Controller().GetCostAnalysis(start, start.AddDays(days), "Asia/Kolkata");
        elapsed.Stop();
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;

        output.WriteLine(
            $"Cost report over 100,000 readings on {provider}: {database.Reads.Count} query, " +
            $"{database.Reads.Sum()} row reads, {allocated / 1024:N0} KiB allocated, {elapsed.ElapsedMilliseconds} ms");
        var report = Json(result);
        ((decimal)report["totalCost"]!).Should().BeApproximately(6000m, 0.000001m);
        // The first and the last day in India are only part of the period.
        report["dailyCosts"]!.AsArray().Should().HaveCount(days + 1);
        // The last read finds the end of the result.
        database.Reads.Sum().Should().BeLessThanOrEqualTo(days * 96 + 1);
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "each reading is read once, not once for each group");
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task CostReport_StopsWhenTheCallerDisconnects(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var controller = database.Controller();
        controller.HttpContext.RequestAborted = new CancellationToken(canceled: true);

        var result = await controller.GetCostAnalysis();

        result.Result.Should().BeOfType<StatusCodeResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status499ClientClosedRequest);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_IsTheSameForAnyReadingCadence(string provider)
    {
        foreach (var readingsPerHour in new[] { 1, 2, 60 })
        {
            await using var database = await TestDatabase.CreateAsync(provider);
            var hour = await CurrentHourAsync();
            await database.AddAsync(Enumerable.Range(0, 48 * readingsPerHour)
                .Select(i => Measured(database.Heater,
                    hour.AddHours(-48).AddMinutes(i * (60 / readingsPerHour)), 60 / readingsPerHour, 1m / readingsPerHour))
                .ToArray());

            var forecast = Json(await database.Controller().GetEnergyForecast(24));

            // 1 kWh every hour.
            ((decimal?)forecast["predictedConsumption"]).Should()
                .BeApproximately(24m, 0.000001m, $"{readingsPerHour} readings an hour carry the same energy");
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_IsTheSameForAnyIntervalLength(string provider)
    {
        // 80 minutes start in exactly three of every four hours.
        foreach (var minutes in new[] { 45, 80, 160, 1440 })
        {
            await using var database = await TestDatabase.CreateAsync(provider);
            // Three days of 1 kW, ending ten minutes before the hour, so intervals run across hours.
            var start = (await CurrentHourAsync()).AddHours(-72).AddMinutes(-10);
            await database.AddAsync(Enumerable.Range(0, 72 * 60 / minutes)
                .Select(i => Measured(database.Heater, start.AddMinutes(i * minutes), minutes, minutes / 60m))
                .ToArray());

            var forecast = Json(await database.Controller().GetEnergyForecast(24));

            using var all = new AssertionScope($"{minutes} minutes");
            ((decimal?)forecast["predictedConsumption"]).Should().BeApproximately(24m, 0.000001m);
            forecast["forecast"]!.AsArray().Select(point => (decimal)point!["predictedConsumption"]!)
                .Should().OnlyContain(kwh => Math.Abs(kwh - 1m) < 0.000001m);
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_LeavesOutDevicesThatWereRarelyMeasured(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var hour = await CurrentHourAsync();
        // One hour a day says nothing about the other 23.
        await database.AddAsync(Enumerable.Range(0, 7)
            .Select(day => Measured(database.Heater, hour.AddHours(-day * 24 - 1), 60, 24m)).ToArray());
        var rare = Json(await database.Controller().GetEnergyForecast(24));

        await database.AddAsync(Enumerable.Range(1, 72)
            .Select(ago => Measured(database.Lamp, hour.AddHours(-ago), 60, 0.01m)).ToArray());
        var both = Json(await database.Controller().GetEnergyForecast(24));

        using var all = new AssertionScope();
        ((bool?)rare["hasSufficientData"]).Should().BeFalse();
        ((int?)rare["devicesLeftOut"]).Should().Be(1);
        ((bool?)both["hasSufficientData"]).Should().BeTrue();
        ((int?)both["devicesLeftOut"]).Should().Be(1);
        ((decimal?)both["predictedConsumption"]).Should().Be(0.24m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_AddsUpTheDevices(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var hour = await CurrentHourAsync();
        await database.AddAsync(Enumerable.Range(1, 72)
            .Select(ago => Measured(database.Lamp, hour.AddHours(-ago), 60, 0.01m))
            // The heater was added later, and is as well measured since.
            .Concat(Enumerable.Range(1, 24).Select(ago => Measured(database.Heater, hour.AddHours(-ago), 60, 1m)))
            .ToArray());

        var forecast = Json(await database.Controller().GetEnergyForecast(24));

        ((decimal?)forecast["predictedConsumption"]).Should().Be(24.24m);
        ((int?)forecast["devicesLeftOut"]).Should().Be(0);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_FollowsTheEnergyUsedAtEachUtcHour(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var hour = await CurrentHourAsync();
        await database.AddAsync(Enumerable.Range(1, 72)
            .Select(hoursAgo => hour.AddHours(-hoursAgo))
            .Select(timestamp => Measured(database.Heater, timestamp, 60, timestamp.Hour / 10m))
            // The hour in progress is incomplete, so it must not count.
            .Append(Measured(database.Heater, hour, 1, 100m))
            // Older than the baseline.
            .Append(Measured(database.Heater, hour.AddDays(-7).AddMinutes(-1), 1, 100m))
            .ToArray());

        var forecast = Json(await database.Controller().GetEnergyForecast(30));

        using var all = new AssertionScope();
        ((bool?)forecast["hasSufficientData"]).Should().BeTrue();
        ((string?)forecast["method"]).Should().Be("average-by-utc-hour");
        ((int?)forecast["hoursWithReadings"]).Should().Be(72);
        ((DateTime?)forecast["baselinePeriod"]?["from"]).Should().Be(hour.AddDays(-7));
        ((DateTime?)forecast["baselinePeriod"]?["to"]).Should().Be(hour);
        var points = forecast["forecast"]!.AsArray();
        points.Should().HaveCount(30);
        foreach (var point in points)
        {
            var timestamp = (DateTime)point!["timestamp"]!;
            timestamp.Kind.Should().Be(DateTimeKind.Utc);
            ((decimal)point["predictedConsumption"]!).Should().Be(timestamp.Hour / 10m);
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_WithoutEnoughHistory_SaysSoInsteadOfGuessing(string provider)
    {
        var histories = new Dictionary<string, int[]>
        {
            ["no readings"] = [],
            ["one hour"] = [1],
            ["23 hours"] = Enumerable.Range(1, 23).ToArray(),
            // Each reading would hold the energy of more than its own hour.
            ["one reading a day"] = Enumerable.Range(0, 7).Select(day => day * 24 + 1).ToArray(),
            ["one reading every two hours"] = Enumerable.Range(0, 84).Select(i => i * 2 + 1).ToArray()
        };

        foreach (var (name, hoursAgo) in histories)
        {
            await using var database = await TestDatabase.CreateAsync(provider);
            var hour = await CurrentHourAsync();
            await database.AddAsync(hoursAgo
                .Select(ago => Measured(database.Heater, hour.AddHours(-ago), 60, 1m))
                .ToArray());

            var forecast = Json(await database.Controller().GetEnergyForecast(24));

            using var all = new AssertionScope(name);
            ((bool?)forecast["hasSufficientData"]).Should().BeFalse();
            ((int?)forecast["hoursWithReadings"]).Should().Be(hoursAgo.Length);
            forecast["forecast"]!.AsArray().Should().BeEmpty();
            ((decimal?)forecast["predictedConsumption"]).Should().BeNull();
            ((decimal?)forecast["confidenceLevel"]).Should().BeNull();
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_IgnoresReadingsWithoutAPeriod(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var hour = await CurrentHourAsync();
        var lastThreeDays = Enumerable.Range(1, 72).Select(ago => hour.AddHours(-ago)).ToArray();
        await database.AddAsync(lastThreeDays.Select(start => Reading(database.Lamp, start, 60m)).ToArray());

        var onlyLegacy = Json(await database.Controller().GetEnergyForecast(24));
        await database.AddAsync(lastThreeDays.Select(start => Measured(database.Heater, start, 60, 1m)).ToArray());
        var both = Json(await database.Controller().GetEnergyForecast(24));

        using var all = new AssertionScope();
        ((bool?)onlyLegacy["hasSufficientData"]).Should().BeFalse();
        ((int?)onlyLegacy["hoursWithReadings"]).Should().Be(0);
        ((decimal?)onlyLegacy["predictedConsumption"]).Should().BeNull();
        ((bool?)both["hasSufficientData"]).Should().BeTrue();
        ((decimal?)both["predictedConsumption"]).Should().Be(24m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Reports_KeepReadingsWithoutAPeriodAndSayHowMuchTheyAre(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var day = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.AddAsync(
            Reading(database.Heater, day, 60m),
            Measured(database.Heater, day.AddHours(1), 60, 1m),
            Measured(database.Heater, day.AddDays(1), 60, 2m));

        var cost = Json(await database.Controller().GetCostAnalysis(day, day.AddDays(2)));
        var consumption = Json(await database.Controller().GetConsumption(day, day.AddDays(2)));

        using var all = new AssertionScope();
        ((decimal?)cost["totalCost"]).Should().Be(7.56m);
        ((decimal?)cost["legacyCost"]).Should().Be(7.2m);
        cost["dailyCosts"]!.AsArray().Select(d => (decimal?)d!["legacyCost"]).Should().Equal(7.2m, 0m);
        ((decimal?)consumption["totalConsumption"]).Should().Be(63m);
        ((decimal?)consumption["legacyConsumption"]).Should().Be(60m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Home_WithSolarPanelsAndABattery_UsesOnlyWhatItsDevicesUse(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var roof = new SmartHomeDevice { UniqueDeviceIdentifier = "roof", DeviceFriendlyName = "Roof", DeviceType = DeviceCategory.SolarPanelSystem };
        var battery = new SmartHomeDevice { UniqueDeviceIdentifier = "battery", DeviceFriendlyName = "Battery", DeviceType = DeviceCategory.BatteryStorageSystem };
        database.Context.AddRange(roof, battery);
        await database.Context.SaveChangesAsync();
        var day = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.AddAsync(
            Measured(database.Heater, day.AddHours(12), 60, 3m),
            Measured(roof.Id, day.AddHours(12), 60, 2m),
            // Charging, and giving it back.
            Measured(battery.Id, day.AddHours(12), 60, 1m),
            Measured(battery.Id, day.AddHours(20), 60, 1m));

        var cost = Json(await database.Controller().GetCostAnalysis(day, day.AddDays(1)));
        var consumption = Json(await database.Controller().GetConsumption(day, day.AddDays(1)));

        using var all = new AssertionScope();
        ((decimal?)consumption["totalConsumption"]).Should().Be(3m);
        consumption["deviceBreakdown"]!.AsArray().Select(d => ((string?)d!["deviceId"], (decimal?)d["consumption"], (decimal?)d["percentage"]))
            .Should().Equal(("heater", 3m, 100m));
        Apart(consumption, "production").Should().Equal(("roof", "Roof", 2m, 0m));
        Apart(consumption, "batteries").Should().Equal(("battery", "Battery", 2m, 0m));
        ((decimal?)cost["totalCost"]).Should().Be(0.36m);
        cost["dailyCosts"]!.AsArray().Select(d => ((decimal?)d!["consumption"], (decimal?)d["cost"], (decimal?)d["meterConsumption"], (decimal?)d["meterCost"]))
            .Should().Equal((3m, 0.36m, 0m, 0m));
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Reports_TellWhatDevicesUseFromWhatMetersSolarPanelsAndBatteriesMeasure(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        // Each measures more kilowatts than the next one, and the heater 1.
        SmartHomeDevice[] others =
        [
            new() { UniqueDeviceIdentifier = "roof", DeviceType = DeviceCategory.SolarPanelSystem },
            new() { UniqueDeviceIdentifier = "inverter", DeviceType = DeviceCategory.SolarInverterUnit },
            new() { UniqueDeviceIdentifier = "battery", DeviceType = DeviceCategory.BatteryStorageSystem },
            new() { UniqueDeviceIdentifier = "meter", DeviceType = DeviceCategory.ElectricityMeterDevice }
        ];
        database.Context.AddRange(others);
        await database.Context.SaveChangesAsync();
        var end = await CurrentHourAsync();
        var start = end.AddHours(-48);
        await database.AddAsync(Enumerable.Range(0, 48)
            .SelectMany(hour => others.Select((device, i) => Measured(device.Id, start.AddHours(hour), 60, 5m - i))
                .Append(Measured(database.Heater, start.AddHours(hour), 60, 1m)))
            .Append(Reading(others[0].Id, start, 60m))
            .ToArray());

        var cost = Json(await database.Controller().GetCostAnalysis(start, end));
        var consumption = Json(await database.Controller().GetConsumption(start, end));
        var forecast = Json(await database.Controller().GetEnergyForecast());

        using var all = new AssertionScope();
        ((decimal?)cost["totalCost"]).Should().Be(17.28m);
        ((decimal?)cost["legacyCost"]).Should().Be(0m, "only the panels have a legacy reading");
        var days = cost["dailyCosts"]!.AsArray();
        days.Sum(d => (decimal)d!["consumption"]!).Should().Be(144m);
        days.Sum(d => (decimal)d!["meterConsumption"]!).Should().Be(96m);
        days.Sum(d => (decimal)d!["cost"]!).Should().Be(17.28m);
        days.Sum(d => (decimal)d!["meterCost"]!).Should().Be(11.52m);
        ((decimal?)consumption["totalConsumption"]).Should().Be(144m);
        ((decimal?)consumption["legacyConsumption"]).Should().Be(0m);
        ((decimal?)consumption["averageConsumption"]).Should().Be(1.5m);
        ((decimal?)consumption["peakConsumption"]).Should().Be(2m);
        consumption["deviceBreakdown"]!.AsArray().Select(d => ((string?)d!["deviceId"], (bool?)d["isMeter"], (decimal?)d["consumption"]))
            .Should().Equal(("meter", true, 96m), ("heater", false, 48m));
        Apart(consumption, "production").Should().Equal(("roof", "", 300m, 60m), ("inverter", "", 192m, 0m));
        Apart(consumption, "batteries").Should().Equal(("battery", "", 144m, 0m));
        ((decimal?)forecast["predictedConsumption"]).Should().Be(24m, "only the heater uses power");
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Reports_LeaveOutTheReadingThatStartsAtTheEnd(string provider)
    {
        foreach (var minutes in new[] { 60, 1440 })
        {
            await using var database = await TestDatabase.CreateAsync(provider);
            var day = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
            // Two days of 1 kW.
            await database.AddAsync(Enumerable.Range(0, 2 * 1440 / minutes)
                .Select(i => Measured(database.Heater, day.AddMinutes(i * minutes), minutes, minutes / 60m))
                .ToArray());

            var consumption = Json(await database.Controller().GetConsumption(day, day.AddDays(1)));
            var cost = Json(await database.Controller().GetCostAnalysis(day, day.AddDays(1)));

            using var all = new AssertionScope($"{minutes} minutes");
            ((decimal?)consumption["totalConsumption"]).Should().Be(24m);
            ((decimal?)consumption["averageConsumption"]).Should().Be(1m);
            ((decimal?)consumption["peakConsumption"]).Should().Be(1m);
            ((decimal?)cost["totalCost"]).Should().Be(2.88m);
            cost["dailyCosts"]!.AsArray().Should().ContainSingle();
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task AverageAndPeak_AreTheSameForAnyReadingCadence(string provider)
    {
        foreach (var readingsPerHour in new[] { 1, 4, 60 })
        {
            await using var database = await TestDatabase.CreateAsync(provider);
            var start = new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
            var minutes = 60 / readingsPerHour;
            // The lamp uses 1 kWh in each of two hours. The heater uses 4 kWh in the second, all in its first half.
            await database.AddAsync(Enumerable.Range(0, 2 * readingsPerHour)
                .Select(i => Measured(database.Lamp, start.AddMinutes(i * minutes), minutes, 1m / readingsPerHour))
                .Concat(Enumerable.Range(0, readingsPerHour).Select(i => Measured(database.Heater,
                    start.AddMinutes(60 + i * minutes), minutes,
                    readingsPerHour == 1 ? 4m : i < readingsPerHour / 2 ? 8m / readingsPerHour : 0m)))
                .Append(Reading(database.Lamp, start, 60m))
                .ToArray());

            var report = Json(await database.Controller().GetConsumption(start, start.AddDays(1)));

            using var all = new AssertionScope($"{readingsPerHour} readings an hour");
            // 6 kWh in the three hours that a device was measured.
            ((decimal?)report["averageConsumption"]).Should().BeApproximately(2m, 0.000001m);
            ((decimal?)report["peakConsumption"]).Should().BeApproximately(4m, 0.000001m);
            ((DateTime?)report["peakTime"]).Should().Be(start.AddHours(1));
            ((decimal?)report["totalConsumption"]).Should().BeApproximately(66m, 0.000001m);
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task AverageAndPeak_AreUnknownWithoutMeasuredReadings(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var day = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.AddAsync(Reading(database.Heater, day, 60m));

        var report = Json(await database.Controller().GetConsumption(day, day.AddDays(1)));

        using var all = new AssertionScope();
        ((decimal?)report["totalConsumption"]).Should().Be(60m);
        report["averageConsumption"].Should().BeNull();
        report["peakConsumption"].Should().BeNull();
        report["peakTime"].Should().BeNull();
    }

    /// <summary>
    /// Records what an index that starts with the timestamp does for a short and a
    /// long period, and what it costs. Only the use of the index is asserted: times
    /// and sizes are for people to compare.
    /// </summary>
    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task TimestampIndex_ServesAShortPeriodInALongHistory(string provider)
    {
        const string index = "IX_EnergyConsumptions_MeasurementTimestamp";
        const string create = $"CREATE INDEX {index} ON EnergyConsumptions (MeasurementTimestamp)";
        await using var database = await TestDatabase.CreateAsync(provider);
        var start = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.AddHistoryAsync(start);
        var designs = new List<(string Name, string? Create)>
        {
            ("the application's schema", null), ("no timestamp index", string.Empty), ("timestamp only", create)
        };
        var plans = new List<string>();
        var reports = new List<string>();
        foreach (var (name, sql) in designs)
        {
            if (sql != null)
            {
                await database.ExecuteAsync(provider == "SqlServer"
                    ? $"DROP INDEX IF EXISTS {index} ON EnergyConsumptions; {sql}"
                    : $"DROP INDEX IF EXISTS {index}; {sql}");
            }

            await database.ResetAsync();
            foreach (var hours in new[] { 1, 240 })
            {
                var from = start.AddHours(48);
                // SQL Server keeps the plan that it made for the first period.
                await database.ResetAsync();
                var fastest = double.MaxValue;
                for (var run = 0; run < 5; run++)
                {
                    var controller = database.Controller();
                    var elapsed = Stopwatch.StartNew();
                    var report = await controller.GetCostAnalysis(from, from.AddHours(hours));
                    fastest = Math.Min(fastest, elapsed.Elapsed.TotalMilliseconds);
                    reports.Add($"{hours}: {Json(report)["dailyCosts"]!.ToJsonString()}");
                }

                plans.Add(await database.LastPlanAsync());
                output.WriteLine($"Timestamp index on {provider}, {name}, {hours} of 301 hours: {fastest:N1} ms; {plans[^1]}");
            }

            output.WriteLine($"Timestamp index on {provider}, {name}, writes: {await database.MeasureWritesAsync()}");
        }

        plans[0].Should().Contain(index);
        reports.Distinct().Should().HaveCount(2, "an index does not change the result for either period");
    }

    private static IEnumerable<(string?, string?, decimal?, decimal?)> Apart(JsonNode report, string part) => report[part]!.AsArray()
        .Select(d => ((string?)d!["deviceId"], (string?)d["deviceName"], (decimal?)d["energy"], (decimal?)d["legacyEnergy"]));

    /// <summary>A reading that knows how many minutes it covers.</summary>
    private static DeviceEnergyConsumption Measured(int deviceId, DateTime start, int minutes, decimal kwh)
    {
        var reading = Reading(deviceId, start, kwh);
        reading.IntervalEnd = start.AddMinutes(minutes);
        return reading;
    }

    /// <summary>A reading as stored before readings had a period.</summary>
    private static DeviceEnergyConsumption Reading(int deviceId, DateTime timestamp, decimal kwh) => new()
    {
        SmartHomeDeviceId = deviceId,
        MeasurementTimestamp = timestamp,
        PowerConsumptionKilowattHours = kwh
    };

    /// <summary>The start of this UTC hour, waiting if the next one is about to begin.</summary>
    private static async Task<DateTime> CurrentHourAsync()
    {
        var now = DateTime.UtcNow;
        if (now is { Minute: 59, Second: >= 40 })
        {
            await Task.Delay(TimeSpan.FromSeconds(61 - now.Second));
            now = DateTime.UtcNow;
        }

        return now.Date.AddHours(now.Hour);
    }

    private static JsonNode Json<T>(ActionResult<T> result) => JsonSerializer.SerializeToNode(
        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value,
        // The options Program.cs gives to the controllers.
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        })!;

    /// <summary>An empty database with two devices, removed at the end of the test.</summary>
    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly string _provider;
        private readonly SqliteConnection _sqlite = new("DataSource=:memory:");

        private TestDatabase(string provider)
        {
            _provider = provider;
            var options = new DbContextOptionsBuilder<SmartHomeDbContext>()
                .AddInterceptors(new QueryRecorder(this));
            if (provider == "SqlServer")
            {
                options.UseSqlServer(new SqlConnectionStringBuilder(SqlServerDataAttribute.Connection)
                {
                    InitialCatalog = $"EnergyReports_{Guid.NewGuid():N}"
                }.ConnectionString);
            }
            else
            {
                // An in-memory SQLite database lives as long as its connection.
                _sqlite.Open();
                options.UseSqlite(_sqlite);
            }

            Context = new SmartHomeDbContext(options.Options);
        }

        public SmartHomeDbContext Context { get; }

        /// <summary>Row reads of each query, in order.</summary>
        public List<int> Reads { get; } = [];

        public (string Sql, DbParameter[] Parameters) LastQuery { get; set; }

        public int Lamp { get; private set; }

        public int Heater { get; private set; }

        public static async Task<TestDatabase> CreateAsync(string provider)
        {
            var database = new TestDatabase(provider);
            if (provider == "SqlServer")
            {
                await database.Context.Database.MigrateAsync();
            }
            else
            {
                await database.Context.Database.EnsureCreatedAsync();
            }

            var lamp = new SmartHomeDevice { UniqueDeviceIdentifier = "lamp" };
            var heater = new SmartHomeDevice { UniqueDeviceIdentifier = "heater" };
            database.Context.AddRange(lamp, heater);
            await database.Context.SaveChangesAsync();
            (database.Lamp, database.Heater) = (lamp.Id, heater.Id);
            return database;
        }

        public async Task AddAsync(params DeviceEnergyConsumption[] readings)
        {
            Context.AddRange(readings.AsEnumerable<object>());
            await Context.SaveChangesAsync();
        }

        /// <summary>Copies the stored readings until there are <paramref name="times"/> of each.</summary>
        public async Task RepeatReadingsAsync(int times)
        {
            var columns = Context.Model.FindEntityType(typeof(DeviceEnergyConsumption))!.GetProperties()
                .Where(property => !property.IsPrimaryKey())
                .Select(property => property.GetColumnName())
                .ToArray();
            var sql = $"INSERT INTO EnergyConsumptions ({string.Join(", ", columns)}) " +
                $"SELECT {string.Join(", ", columns.Select(column => $"original.{column}"))} " +
                "FROM EnergyConsumptions original CROSS JOIN " +
                $"(SELECT Id FROM EnergyConsumptions WHERE Id < {times}) copy";
            await Context.Database.ExecuteSqlRawAsync(sql);
        }

        /// <summary>90,300 readings: five devices, once a minute, for 301 hours.</summary>
        public async Task AddHistoryAsync(DateTime start)
        {
            var others = Enumerable.Range(3, 3).Select(i => new SmartHomeDevice { UniqueDeviceIdentifier = $"device-{i}" }).ToArray();
            Context.AddRange(others.AsEnumerable<object>());
            await Context.SaveChangesAsync();
            int[] devices = [Lamp, Heater, .. others.Select(device => device.Id)];
            // Binary fractions add up to the same total in any order.
            await AddAsync(Enumerable.Range(0, 60)
                .SelectMany(minute => devices.Select(device => Measured(device, start.AddMinutes(minute), 1, 0.5m)))
                .ToArray());
            await CopyFirstHourAsync(firstHour: 1, hours: 300);
        }

        private Task CopyFirstHourAsync(int firstHour, int hours)
        {
            var columns = Context.Model.FindEntityType(typeof(DeviceEnergyConsumption))!.GetProperties()
                .Where(property => !property.IsPrimaryKey())
                .Select(property => property.GetColumnName())
                .ToArray();
            string Later(string column) => _provider == "SqlServer"
                ? $"DATEADD(hour, copy.Id - 1 + {firstHour}, original.{column})"
                : $"strftime('%Y-%m-%d %H:%M:%S', original.{column}, (copy.Id - 1 + {firstHour}) || ' hours')";
            return ExecuteAsync($"INSERT INTO EnergyConsumptions ({string.Join(", ", columns)}) " +
                $"SELECT {string.Join(", ", columns.Select(column => column is "MeasurementTimestamp" or "IntervalEnd" ? Later(column) : $"original.{column}"))} " +
                $"FROM EnergyConsumptions original CROSS JOIN EnergyConsumptions copy " +
                $"WHERE original.Id <= 300 AND copy.Id <= {hours} ORDER BY copy.Id, original.Id");
        }

        public Task ExecuteAsync(string sql) => Context.Database.ExecuteSqlRawAsync(sql);

        /// <summary>Removes stored plans and the empty pages of earlier writes, so that designs compare.</summary>
        public Task ResetAsync() => _provider == "SqlServer"
            ? ExecuteAsync("ALTER INDEX ALL ON EnergyConsumptions REBUILD; ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE")
            : Task.CompletedTask;

        /// <summary>How the database answered the last report.</summary>
        public async Task<string> LastPlanAsync()
        {
            var connection = Context.Database.GetDbConnection();
            await Context.Database.OpenConnectionAsync();
            try
            {
                await using var command = connection.CreateCommand();
                if (_provider != "SqlServer")
                {
                    command.CommandText = $"EXPLAIN QUERY PLAN {LastQuery.Sql}";
                    foreach (var parameter in LastQuery.Parameters)
                    {
                        command.Parameters.Add(new SqliteParameter(parameter.ParameterName, parameter.Value));
                    }

                    await using var steps = await command.ExecuteReaderAsync();
                    var details = new List<string>();
                    while (await steps.ReadAsync())
                    {
                        details.Add(steps.GetString(3));
                    }

                    return string.Join("; ", details);
                }

                command.CommandText =
                    """
                    SELECT TOP 1 stats.last_logical_reads, query_plan.query_plan
                    FROM sys.dm_exec_query_stats stats
                    CROSS APPLY sys.dm_exec_plan_attributes(stats.plan_handle) attribute
                    CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) text
                    CROSS APPLY sys.dm_exec_query_plan(stats.plan_handle) query_plan
                    WHERE attribute.attribute = 'dbid' AND CONVERT(int, attribute.value) = DB_ID()
                        AND text.text LIKE '%EnergyConsumptions%GROUP BY%' AND text.text NOT LIKE '%dm_exec%'
                    ORDER BY stats.last_execution_time DESC
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                (await reader.ReadAsync()).Should().BeTrue("the report has just run");
                XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
                var operators = XDocument.Parse(reader.GetString(1)).Descendants(ns + "RelOp")
                    .Select(step => (Name: (string?)step.Attribute("PhysicalOp"), Index: (string?)step.Elements().Elements(ns + "Object").FirstOrDefault()?.Attribute("Index")))
                    .Where(step => step.Index != null)
                    .Select(step => $"{step.Name} {step.Index}");
                return $"{string.Join("; ", operators)}; {reader.GetInt64(0):N0} page reads";
            }
            finally
            {
                await Context.Database.CloseConnectionAsync();
            }
        }

        /// <summary>The size of the table with its indexes, and the cost of adding another 30 hours to it.</summary>
        public async Task<string> MeasureWritesAsync()
        {
            var size = await Context.Database.SqlQueryRaw<long>(_provider == "SqlServer"
                ? "SELECT SUM(used_page_count) * 8 AS Value FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('EnergyConsumptions')"
                : """
                  SELECT (page_count - freelist_count) * page_size / 1024 AS Value
                  FROM pragma_page_count, pragma_freelist_count, pragma_page_size
                  """).SingleAsync();
            var fastest = double.MaxValue;
            var log = string.Empty;
            for (var run = 0; run < 5; run++)
            {
                await using var transaction = await Context.Database.BeginTransactionAsync();
                var elapsed = Stopwatch.StartNew();
                await CopyFirstHourAsync(firstHour: 400, hours: 30);
                fastest = Math.Min(fastest, elapsed.Elapsed.TotalMilliseconds);
                if (_provider == "SqlServer")
                {
                    var bytes = await Context.Database.SqlQueryRaw<long>(
                        """
                        SELECT used.database_transaction_log_bytes_used AS Value
                        FROM sys.dm_tran_database_transactions used
                        JOIN sys.dm_tran_session_transactions mine ON mine.transaction_id = used.transaction_id
                        WHERE mine.session_id = @@SPID AND used.database_id = DB_ID()
                        """).SingleAsync();
                    log = $", {bytes / 9000} log bytes a reading";
                }

                await transaction.RollbackAsync();
            }

            return $"table and indexes {size:N0} KiB, 9,000 more readings in {fastest:N0} ms{log}";
        }

        public EnergyController Controller()
        {
            Context.ChangeTracker.Clear();
            var price = Options.Create(new EnergyPriceSettings { PerKwh = 0.12m, Currency = "EUR" });
            return new EnergyController(Context, price, NullLogger<EnergyController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        public async ValueTask DisposeAsync()
        {
            if (_provider == "SqlServer")
            {
                await Context.Database.EnsureDeletedAsync();
            }

            await Context.DisposeAsync();
            await _sqlite.DisposeAsync();
        }
    }

    private sealed class QueryRecorder(TestDatabase database) : DbCommandInterceptor
    {
        public override InterceptionResult DataReaderClosing(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            Record(command, eventData);
            return result;
        }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            Record(command, eventData);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command, DataReaderClosingEventData eventData)
        {
            database.Reads.Add(eventData.ReadCount);
            database.LastQuery = (command.CommandText, command.Parameters.Cast<DbParameter>().ToArray());
        }
    }
}

/// <summary>Runs alone, because it measures the allocations of the whole process.</summary>
[CollectionDefinition(nameof(EnergyReportQueryTests), DisableParallelization = true)]
public sealed class EnergyReportQueryCollection;

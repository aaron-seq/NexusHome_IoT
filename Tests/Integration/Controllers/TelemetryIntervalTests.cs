using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Energy comes from measured intervals: average watts from a start to an end.
/// The whole application runs on real databases, because the in-memory provider
/// has no constraints, transactions or migrations.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "DeviceController")]
public sealed class TelemetryIntervalTests
{
    private const string Meter = "interval-meter-01";
    private static readonly DateTime Start = DateTime.UtcNow.Date.AddDays(-2);

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ConstantPower_UsesTheSameEnergyAtAnyCadence(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        using var all = new AssertionScope();
        foreach (var reportsPerHour in new[] { 1, 4, 60 })
        {
            var device = $"meter-{reportsPerHour}";
            await app.RegisterAsync(device);
            var length = TimeSpan.FromHours(1) / reportsPerHour;
            for (var i = 0; i < reportsPerHour; i++)
            {
                var sent = await app.SendAsync(device, Start + i * length, Start + (i + 1) * length, 1000);
                sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
            }

            var readings = await app.ReadEnergyAsync(device);

            readings.Should().HaveCount(reportsPerHour);
            readings.Sum(Kwh).Should().BeApproximately(1m, 0.0000001m, $"1 kW for an hour is 1 kWh in {reportsPerHour} reports");
            readings.Sum(Cost).Should().BeApproximately(0.12m, 0.000001m);
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task SmallReading_KeepsItsCost(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);

        // A 10 W lamp for one minute.
        await app.SendAsync(Meter, Start, Start.AddMinutes(1), 10);

        var reading = (await app.ReadEnergyAsync(Meter)).Should().ContainSingle().Subject;
        Cost(reading).Should().BeApproximately(0.00002m, 0.0000001m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task PowerWithoutAnInterval_UpdatesTheDeviceButRecordsNoEnergy(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);

        var sent = await app.Client.PostAsJsonAsync("/api/Device/telemetry", new { deviceId = Meter, powerConsumption = 40 });

        sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var device = await app.Client.GetFromJsonAsync<JsonElement>($"/api/Device/{Meter}");
        device.GetProperty("powerConsumption").GetDecimal().Should().Be(40m);
        device.GetProperty("isOnline").GetBoolean().Should().BeTrue();
        (await app.ReadEnergyAsync(Meter)).Should().BeEmpty();
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task RetriedInterval_CountsOnce(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);
        Task<HttpResponseMessage> Send() => app.SendAsync(Meter, Start, Start.AddHours(1), 333.3333m);

        var together = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Send()));
        var later = await Send();

        together.Append(later).Should().OnlyContain(response => response.StatusCode == HttpStatusCode.Accepted);
        var reading = (await app.ReadEnergyAsync(Meter)).Should().ContainSingle().Subject;
        Kwh(reading).Should().Be(0.3333333m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Database_RefusesTheSameIntervalTwice(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);
        await app.SendAsync(Meter, Start, Start.AddHours(1), 1000);
        await using var context = app.CreateContext();

        // As if a writer had not looked for the stored one.
        context.EnergyConsumptions.Add(new DeviceEnergyConsumption
        {
            SmartHomeDeviceId = (await context.SmartDevices.SingleAsync()).Id,
            MeasurementTimestamp = Start,
            IntervalEnd = Start.AddHours(1),
            PowerConsumptionKilowattHours = 1m
        });
        var save = () => context.SaveChangesAsync();

        await save.Should().ThrowAsync<DbUpdateException>();
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task IntervalsThatOverlapEachOther_AreNotBothStoredWhenSentTogether(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);

        // Every interval has its own start, so no two of them are the same reading.
        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(i => app.SendAsync(Meter, Start.AddMinutes(i), Start.AddMinutes(i + 60), 1000)));

        responses.Select(response => response.StatusCode).Should().BeEquivalentTo(
            Enumerable.Repeat(HttpStatusCode.Conflict, 7).Append(HttpStatusCode.Accepted));
        (await app.ReadEnergyAsync(Meter)).Should().ContainSingle();
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task OverlappingOrContradictingInterval_IsRejectedAndChangesNothing(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);
        await app.SendAsync(Meter, Start.AddHours(10), Start.AddHours(11), 1000, powerConsumption: 1000);
        var rejected = new Dictionary<string, (double From, double To, decimal Watts)>
        {
            ["same period, other power"] = (10, 11, 500),
            ["starts inside"] = (10.5, 11.5, 1000),
            ["ends inside"] = (9.5, 10.5, 1000),
            ["lies inside"] = (10.25, 10.75, 1000),
            ["same start, later end"] = (10, 12, 1000),
            ["surrounds it"] = (0, 24, 1000)
        };

        using var all = new AssertionScope();
        foreach (var (name, (from, to, watts)) in rejected)
        {
            var response = await app.SendAsync(Meter, Start.AddHours(from), Start.AddHours(to), watts, powerConsumption: 5);
            response.StatusCode.Should().Be(HttpStatusCode.Conflict, name);
        }

        (await app.ReadEnergyAsync(Meter)).Sum(Kwh).Should().Be(1m);
        var device = await app.Client.GetFromJsonAsync<JsonElement>($"/api/Device/{Meter}");
        device.GetProperty("powerConsumption").GetDecimal().Should().Be(1000m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task GapsAndLateIntervals_AreAccepted(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);
        await app.RegisterAsync("other-meter");

        // Out of order, touching each other, and with nothing from 04:00 to 09:00.
        foreach (var hour in new[] { 3, 1, 2, 9 })
        {
            var sent = await app.SendAsync(Meter, Start.AddHours(hour), Start.AddHours(hour + 1), hour * 100);
            sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        // Another device may report the same period.
        (await app.SendAsync("other-meter", Start.AddHours(1), Start.AddHours(2), 50)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        // In order of time, whatever the order of arrival.
        (await app.ReadEnergyAsync(Meter)).Select(Kwh).Should().Equal(0.1m, 0.2m, 0.3m, 0.9m);
    }

    [Fact]
    public async Task InvalidInterval_IsRejectedAndRecordsNothing()
    {
        await using var app = await TestApp.StartAsync("Sqlite");
        await app.RegisterAsync(Meter);
        var end = Start.AddHours(1);
        var soon = DateTime.UtcNow.AddMinutes(10);
        var invalid = new Dictionary<string, object>
        {
            ["negative power"] = new { start = Start, end, averageWatts = -0.4 },
            ["more power than a home can use"] = new { start = Start, end, averageWatts = 100_000.1 },
            ["no power"] = new { start = Start, end },
            ["no start"] = new { end, averageWatts = 100 },
            ["no end"] = new { start = Start, averageWatts = 100 },
            ["empty"] = new { start = Start, end = Start, averageWatts = 100 },
            ["ends before it starts"] = new { start = end, end = Start, averageWatts = 100 },
            ["longer than a day"] = new { start = Start, end = Start.AddDays(1).AddTicks(1), averageWatts = 100 },
            ["in the future"] = new { start = soon.AddHours(-1), end = soon, averageWatts = 100 },
            ["no time zone"] = new { start = "2026-03-01T10:00:00", end = "2026-03-01T11:00:00", averageWatts = 100 }
        };

        using var all = new AssertionScope();
        foreach (var (name, interval) in invalid)
        {
            var response = await app.Client.PostAsJsonAsync("/api/Device/telemetry", new { deviceId = Meter, interval });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, name);
        }

        foreach (var powerConsumption in new[] { -0.4, 100_000.1 })
        {
            var response = await app.Client.PostAsJsonAsync("/api/Device/telemetry", new { deviceId = Meter, powerConsumption });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        await using var context = app.CreateContext();
        (await context.EnergyConsumptions.CountAsync()).Should().Be(0);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ElectricalValues_AreLimitedToWhatTheColumnsHold(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);
        var interval = new { start = Start, end = Start.AddHours(1), averageWatts = 1000 };
        var limits = new Dictionary<string, (decimal Largest, decimal Step)>
        {
            ["voltage"] = (999_999.9999m, 0.0001m),
            ["current"] = (999_999.9999m, 0.0001m),
            ["frequency"] = (999_999.99m, 0.01m),
            ["powerFactor"] = (9_999.9999m, 0.0001m)
        };
        Task<HttpResponseMessage> Send(IEnumerable<KeyValuePair<string, object>> values) =>
            app.Client.PostAsJsonAsync("/api/Device/telemetry",
                new Dictionary<string, object>(values) { ["deviceId"] = Meter, ["interval"] = interval });

        using var all = new AssertionScope();
        foreach (var (name, (largest, step)) in limits)
        {
            foreach (var value in new[] { largest + step, -largest - step })
            {
                var response = await Send([new(name, value)]);
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{name} is {value}");
            }
        }

        (await app.ReadEnergyAsync(Meter)).Should().BeEmpty();
        var accepted = await Send(limits.Select(limit => new KeyValuePair<string, object>(limit.Key, limit.Value.Largest)));
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var reading = (await app.ReadEnergyAsync(Meter)).Should().ContainSingle().Subject;
        limits.Keys.Select(name => reading.GetProperty(name).GetDecimal())
            .Should().Equal(limits.Values.Select(limit => limit.Largest));
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ReturnedTimes_EndInZAndCanBeSentBack(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);
        await app.SendAsync(Meter, Start, Start.AddHours(1), 1000, powerConsumption: 1000);
        var reading = (await app.ReadEnergyAsync(Meter)).Should().ContainSingle().Subject;

        var sentBack = await app.Client.PostAsJsonAsync("/api/Device/telemetry", new
        {
            deviceId = Meter,
            interval = new
            {
                start = reading.GetProperty("timestamp"),
                end = reading.GetProperty("intervalEnd"),
                averageWatts = 1000
            }
        });

        using var all = new AssertionScope();
        sentBack.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await app.ReadEnergyAsync(Meter)).Should().ContainSingle();
        foreach (var path in new[]
        {
            "Device", $"Device/{Meter}/energy", $"v1/SmartDevices/{Meter}", "Energy/consumption", "Energy/cost", "Energy/forecast"
        })
        {
            var body = await app.Client.GetStringAsync($"/api/{path}");
            Regex.Matches(body, "\"\\d{4}-\\d\\d-\\d\\dT[^\"]*\"").Select(match => match.Value)
                .Should().NotBeEmpty(path).And.OnlyContain(time => time.EndsWith("Z\""), path);
        }
    }

    [Fact]
    public async Task IntervalAtTheLimits_IsAccepted()
    {
        await using var app = await TestApp.StartAsync("Sqlite");
        await app.RegisterAsync(Meter);

        var longest = await app.SendAsync(Meter, Start, Start.AddDays(1), 100_000);
        // The clock of the device is a little fast.
        var ahead = await app.SendAsync(Meter, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(4), 0);
        var withOffset = await app.Client.PostAsJsonAsync("/api/Device/telemetry", new
        {
            deviceId = Meter,
            interval = new
            {
                start = new DateTimeOffset(Start.AddHours(-1)).ToOffset(TimeSpan.FromHours(2)),
                end = new DateTimeOffset(Start).ToOffset(TimeSpan.FromHours(-5)),
                averageWatts = 1000
            }
        });

        new[] { longest, ahead, withOffset }.Should().OnlyContain(response => response.StatusCode == HttpStatusCode.Accepted);
        await using var context = app.CreateContext();
        var readings = await context.EnergyConsumptions.AsNoTracking().OrderBy(e => e.MeasurementTimestamp).ToListAsync();
        readings.Select(e => e.PowerConsumptionKilowattHours).Should().Equal(1m, 2400m, 0m);
        readings[0].MeasurementTimestamp.Should().Be(Start.AddHours(-1), "times are stored in UTC");
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task DeviceManager_StoresTheSameReadingAsTheApi(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Meter);
        await app.RegisterAsync("api-meter");
        var interval = new { start = Start, end = Start.AddMinutes(30), averageWatts = 500 };
        using (var scope = app.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
            var id = (await context.SmartDevices.SingleAsync(d => d.UniqueDeviceIdentifier == Meter)).Id;
            var manager = scope.ServiceProvider.GetRequiredService<ISmartDeviceManager>();
            await manager.ProcessTelemetryDataAsync(id, JsonSerializer.SerializeToElement(new { power = 510, interval }));
            await manager.ProcessTelemetryDataAsync(id, JsonSerializer.SerializeToElement(new { power = 520 }));
        }

        var retried = await app.SendAsync(Meter, Start, Start.AddMinutes(30), 500);
        await app.SendAsync("api-meter", Start, Start.AddMinutes(30), 500);

        retried.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var fromManager = (await app.ReadEnergyAsync(Meter)).Should().ContainSingle().Subject;
        var fromApi = (await app.ReadEnergyAsync("api-meter")).Should().ContainSingle().Subject;
        Kwh(fromManager).Should().Be(0.25m).And.Be(Kwh(fromApi));
        Cost(fromManager).Should().Be(0.03m).And.Be(Cost(fromApi));
    }

    [Fact]
    public async Task PowerHistory_ComesFromTheMeasuredIntervals()
    {
        await using var app = await TestApp.StartAsync("Sqlite");
        await app.RegisterAsync(Meter);
        for (var minute = 0; minute < 3; minute++)
        {
            await app.SendAsync(Meter, Start.AddMinutes(minute), Start.AddMinutes(minute + 1), 1000, powerConsumption: 1000);
        }

        await using (var context = app.CreateContext())
        {
            // Stored before intervals existed, so nobody knows its power.
            context.EnergyConsumptions.Add(new DeviceEnergyConsumption
            {
                SmartHomeDeviceId = (await context.SmartDevices.SingleAsync()).Id,
                MeasurementTimestamp = Start.AddMinutes(1),
                PowerConsumptionKilowattHours = 5m
            });
            await context.SaveChangesAsync();
        }

        using var scope = app.Services.CreateScope();
        var analyzer = scope.ServiceProvider.GetRequiredService<IEnergyConsumptionAnalyzer>();
        var history = await analyzer.AnalyzeHistoricalConsumptionAsync(Start, Start.AddDays(1), EnergyAggregationInterval.Hourly);
        var anomalies = await analyzer.DetectConsumptionAnomaliesAsync(TimeSpan.FromDays(7));
        var forecast = await analyzer.PredictFutureConsumptionAsync(Start.AddHours(12), Start.AddHours(12));

        using var all = new AssertionScope();
        history.PeakPowerConsumptionWatts.Should().BeApproximately(1000m, 0.001m);
        history.TimeSeriesData.Should().ContainSingle()
            .Which.AveragePowerWatts.Should().BeApproximately(1000m, 0.001m);
        anomalies.Should().BeEmpty("the device uses as much as before");
        // The analyzer expects 1.3 times the average power at noon.
        forecast.ForecastData.Should().ContainSingle()
            .Which.PredictedConsumptionKwh.Should().BeApproximately(1.3m, 0.00001m);
    }

    [Fact]
    public async Task Analyzer_LeavesOutTheIntervalThatStartsAtTheEnd()
    {
        await using var app = await TestApp.StartAsync("Sqlite");
        await app.RegisterAsync(Meter);
        for (var hour = 0; hour < 3; hour++)
        {
            await app.SendAsync(Meter, Start.AddHours(hour), Start.AddHours(hour + 1), 1000);
        }

        using var scope = app.Services.CreateScope();
        var analyzer = scope.ServiceProvider.GetRequiredService<IEnergyConsumptionAnalyzer>();
        var history = await analyzer.AnalyzeHistoricalConsumptionAsync(Start, Start.AddHours(2), EnergyAggregationInterval.Hourly);
        var costs = await analyzer.CalculateEnergyCostsAsync(Start, Start.AddHours(2), new UtilityRateSchedule());

        using var all = new AssertionScope();
        history.TotalEnergyConsumedKwh.Should().Be(2m);
        history.TimeSeriesData.Should().HaveCount(2);
        costs.TotalEnergyCost.Should().Be(0.24m);
    }

    /// <summary>Changing a column rewrites the table, which takes longer than any request may.</summary>
    [Theory, SqlServerData]
    public async Task Migration_HasMoreTimeThanARequest(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);

        using var all = new AssertionScope();
        app.Commands.Should().Contain(command => command.Sql.Contains("ALTER COLUMN [PowerConsumptionKilowattHours]"))
            .Which.Timeout.Should().Be(3600);
        app.Commands.Where(command => command.Sql.Contains("INSERT INTO [Users]"))
            .Should().NotBeEmpty().And.OnlyContain(command => command.Timeout == 120);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task DatabaseFromBeforeIntervals_KeepsItsReadingsAndStillWorks(string provider)
    {
        await using var app = new TestApp(provider);
        await CreateOldDatabaseAsync(app);

        await app.SignInAsync();
        var sent = await app.SendAsync(Meter, Start.AddHours(1), Start.AddHours(2), 1000);
        var readings = await app.ReadEnergyAsync(Meter);
        var cost = await app.Client.GetFromJsonAsync<JsonElement>("/api/Energy/cost");
        var forecast = await app.Client.GetFromJsonAsync<JsonElement>("/api/Energy/forecast");

        using (new AssertionScope())
        {
            sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
            // The largest values that the old columns could hold.
            readings.Select(Kwh).Should().Equal(99999999.9999m, 99999999.9999m, 1m);
            readings.Select(Cost).Should().Equal(9999999999.99m, 9999999999.99m, 0.12m);
            readings.Select(reading => Property(reading, "isLegacy")?.GetBoolean()).Should().Equal(true, true, false);
            Property(cost, "legacyCost")?.GetDecimal().Should().Be(19999999999.98m);
            forecast.GetProperty("hasSufficientData").GetBoolean().Should().BeFalse();
        }

        if (provider == "SqlServer")
        {
            await using var context = app.CreateContext();
            (await context.Database.GetAppliedMigrationsAsync()).Should().HaveCountGreaterThan(1)
                .And.Equal(context.Database.GetMigrations());

            await context.GetService<IMigrator>().MigrateAsync("InitialCreate");

            (await context.Database.SqlQuery<decimal>($"SELECT PowerConsumptionKilowattHours AS Value FROM EnergyConsumptions")
                .ToListAsync()).Should().BeEquivalentTo([99999999.9999m, 99999999.9999m, 1m]);
        }
        else
        {
            await using var upgraded = app.CreateContext();
            await using var other = new TestApp(provider);
            await using var created = other.CreateContext();
            await created.Database.EnsureCreatedAsync();

            (await ReadEnergySchemaAsync(upgraded)).Should().BeEquivalentTo(await ReadEnergySchemaAsync(created));
        }
    }

    private static Task<List<string>> ReadEnergySchemaAsync(SmartHomeDbContext context) => context.Database.SqlQuery<string>(
        $"""
        SELECT name AS Value FROM pragma_table_info('EnergyConsumptions')
        UNION ALL SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'EnergyConsumptions'
        """).ToListAsync();

    /// <summary>The check that <c>dotnet ef migrations has-pending-model-changes</c> makes.</summary>
    [Fact]
    public void Migrations_MatchTheModel()
    {
        using var context = new SmartHomeDbContextFactory().CreateDbContext([]);
        var migrations = context.GetService<IMigrationsAssembly>();
        var newest = migrations.CreateMigration(migrations.Migrations.Values.Last(), context.Database.ProviderName!);
        IRelationalModel Relational(IModel model) => context.GetService<IModelRuntimeInitializer>()
            .Initialize(model is IMutableModel mutable ? mutable.FinalizeModel() : model)
            .GetRelationalModel();
        var current = context.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        var differ = context.GetService<IMigrationsModelDiffer>();

        differ.GetDifferences(Relational(migrations.ModelSnapshot!.Model), current).Should().BeEmpty();
        differ.GetDifferences(Relational(newest.TargetModel), current).Should().BeEmpty();
    }

    /// <summary>A database as the application created it before readings had an interval.</summary>
    private static async Task CreateOldDatabaseAsync(TestApp app)
    {
        await using var context = app.CreateContext();
        if (app.Provider == "SqlServer")
        {
            await context.GetService<IMigrator>().MigrateAsync("InitialCreate");
        }
        else
        {
            await context.Database.EnsureCreatedAsync();
            await context.Database.ExecuteSqlRawAsync(
                """
                DROP TABLE "EnergyConsumptions";
                CREATE TABLE "EnergyConsumptions" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_EnergyConsumptions" PRIMARY KEY AUTOINCREMENT,
                    "SmartHomeDeviceId" INTEGER NOT NULL,
                    "PowerConsumptionKilowattHours" decimal(12,4) NOT NULL,
                    "VoltageReading" decimal(10,4) NOT NULL,
                    "CurrentReading" decimal(10,4) NOT NULL,
                    "PowerFactorReading" decimal(8,4) NOT NULL,
                    "FrequencyReading" decimal(8,2) NOT NULL,
                    "CalculatedCostAmount" decimal(12,2) NOT NULL,
                    "MeasurementTimestamp" TEXT NOT NULL,
                    "EnergySource" INTEGER NOT NULL,
                    "AppliedTariffRate" TEXT NULL,
                    "CarbonFootprintGrams" decimal(8,4) NOT NULL,
                    "PowerQualityIndicator" INTEGER NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL,
                    "IsActive" INTEGER NOT NULL,
                    CONSTRAINT "FK_EnergyConsumptions_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId")
                        REFERENCES "SmartDevices" ("Id") ON DELETE CASCADE);
                CREATE INDEX "IX_EnergyConsumptions_SmartHomeDeviceId_MeasurementTimestamp"
                    ON "EnergyConsumptions" ("SmartHomeDeviceId", "MeasurementTimestamp");
                """);
        }

        var device = new SmartHomeDevice { UniqueDeviceIdentifier = Meter, DeviceFriendlyName = "Meter", ManufacturerName = "Acme" };
        context.SmartDevices.Add(device);
        await context.SaveChangesAsync();
        // Two reports in the same instant were possible.
        for (var i = 0; i < 2; i++)
        {
            await context.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO EnergyConsumptions (SmartHomeDeviceId, PowerConsumptionKilowattHours, VoltageReading, CurrentReading,
                    PowerFactorReading, FrequencyReading, CalculatedCostAmount, MeasurementTimestamp, EnergySource,
                    CarbonFootprintGrams, PowerQualityIndicator, CreatedAt, UpdatedAt, IsActive)
                VALUES ({device.Id}, 99999999.9999, 220, 0, 0.95, 50, 9999999999.99, {Start}, 0, 0, 1, {Start}, {Start}, 1)
                """);
        }
    }

    private static decimal Kwh(JsonElement reading) => reading.GetProperty("powerConsumptionKwh").GetDecimal();

    private static decimal Cost(JsonElement reading) => reading.GetProperty("costEstimate").GetDecimal();

    private static JsonElement? Property(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : null;

    /// <summary>The application on its own database, removed at the end of the test.</summary>
    private sealed class TestApp : WebApplicationFactory<Program>
    {
        private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
        private readonly string _file = Path.Combine(Path.GetTempPath(), $"telemetry-{Guid.NewGuid():N}.db");
        private readonly string _connection;

        public TestApp(string provider)
        {
            Provider = provider;
            _connection = provider == "SqlServer"
                ? new SqlConnectionStringBuilder(SqlServerDataAttribute.Connection)
                {
                    InitialCatalog = Path.GetFileNameWithoutExtension(_file)
                }.ConnectionString
                : $"Data Source={_file}";
        }

        public string Provider { get; }

        public HttpClient Client { get; private set; } = null!;

        /// <summary>What the application ran on the database, with the seconds that each command may take.</summary>
        public ConcurrentQueue<(string Sql, int Timeout)> Commands { get; } = new();

        public static async Task<TestApp> StartAsync(string provider)
        {
            var app = new TestApp(provider);
            await app.SignInAsync();
            return app;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Production has no demo data and no simulated readings.
            builder.UseEnvironment("Production");
            builder.UseSetting("Database:Provider", Provider);
            builder.UseSetting("ConnectionStrings:DefaultConnection", _connection);
            builder.UseSetting("ConnectionStrings:Redis", string.Empty);
            builder.UseSetting("JwtAuthentication:SecretKey", "integration-test-signing-key-not-used-in-production");
            builder.UseSetting("InitialAdmin:Password", _adminPassword);
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            // Nothing listens on this port, so the tests never reach a real broker.
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", "1");
            builder.ConfigureTestServices(services =>
            {
                var options = services.Single(service => service.ServiceType == typeof(DbContextOptions<SmartHomeDbContext>));
                services.AddScoped(provider => new DbContextOptionsBuilder<SmartHomeDbContext>(
                    (DbContextOptions<SmartHomeDbContext>)options.ImplementationFactory!(provider))
                    .AddInterceptors(new CommandRecorder(Commands)).Options);
            });
        }

        public async Task SignInAsync()
        {
            Client = CreateClient();
            var response = await Client.PostAsJsonAsync("/api/v1/Auth/login",
                new { username = "admin", password = _adminPassword });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        }

        public async Task RegisterAsync(string deviceId)
        {
            var response = await Client.PostAsJsonAsync("/api/v1/SmartDevices", new
            {
                uniqueDeviceIdentifier = deviceId,
                deviceFriendlyName = "Meter",
                manufacturerName = "Acme",
                deviceType = (int)DeviceCategory.EnergyMeter
            });
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        public Task<HttpResponseMessage> SendAsync(
            string deviceId, DateTime start, DateTime end, decimal averageWatts, decimal? powerConsumption = null) =>
            Client.PostAsJsonAsync("/api/Device/telemetry",
                new { deviceId, powerConsumption, interval = new { start, end, averageWatts } });

        public async Task<List<JsonElement>> ReadEnergyAsync(string deviceId) =>
            (await Client.GetFromJsonAsync<List<JsonElement>>($"/api/Device/{deviceId}/energy"))!;

        public SmartHomeDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<SmartHomeDbContext>();
            return new SmartHomeDbContext((Provider == "SqlServer"
                ? options.UseSqlServer(_connection)
                : options.UseSqlite(_connection)).Options);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            await using var context = CreateContext();
            await context.Database.EnsureDeletedAsync();
        }
    }

    private sealed class CommandRecorder(ConcurrentQueue<(string Sql, int Timeout)> commands) : DbCommandInterceptor
    {
        public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
        {
            commands.Enqueue((result.CommandText, result.CommandTimeout));
            return result;
        }
    }
}

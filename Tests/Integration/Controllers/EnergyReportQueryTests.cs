using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NexusHome.IoT.Controllers;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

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
            Reading(database.Heater, day.AddDays(2).AddHours(9), 0.5m, 0.06m),
            // Midnight belongs to the day that starts.
            Reading(database.Lamp, day.AddDays(1), 0.2m, 0.02m),
            Reading(database.Lamp, day.AddDays(1).AddTicks(-1), 0.1m, 0.01m),
            Reading(database.Heater, day.AddHours(5), 1.2345m, 0.15m),
            // Stored without a cost, as simulated readings are outside Development.
            Reading(database.Heater, day.AddHours(6), 1m, 0m),
            Reading(database.Lamp, day.AddTicks(-1), 50m, 6m),
            Reading(database.Lamp, day.AddDays(3).AddTicks(1), 50m, 6m));

        var report = Json(await database.Controller().GetCostAnalysis(day, day.AddDays(3)));

        using var all = new AssertionScope();
        report["dailyCosts"]!.AsArray()
            .Select(d => ((DateTime)d!["date"]!, (decimal)d["consumption"]!, (decimal)d["cost"]!))
            .Should().Equal(
                (day, 2.3345m, 0.16m),
                (day.AddDays(1), 0.2m, 0.02m),
                (day.AddDays(2), 0.5m, 0.06m));
        ((decimal)report["totalCost"]!).Should().Be(0.24m);
        ((decimal)report["averageCostPerKwh"]!).Should().Be(0.24m / 3.0345m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task CostReport_WithoutReadings_KeepsTheDefaultRate(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);

        var report = Json(await database.Controller().GetCostAnalysis());

        using var all = new AssertionScope();
        report["dailyCosts"]!.AsArray().Should().BeEmpty();
        ((decimal)report["totalCost"]!).Should().Be(0m);
        ((decimal)report["averageCostPerKwh"]!).Should().Be(0.12m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task CostReport_Over100kReadings_ReadsOneRowPerDay(string provider)
    {
        const int days = 30;
        await using var database = await TestDatabase.CreateAsync(provider);
        var start = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await database.AddAsync(Enumerable.Range(0, 1000)
            .Select(i => Reading(database.Heater, start.AddMinutes(i * 43), 0.5m, 0.06m))
            .ToArray());
        await database.RepeatReadingsAsync(100);
        (await database.Context.EnergyConsumptions.CountAsync()).Should().Be(100_000);
        // Compiles the query, so the measurement shows only the work per request.
        await database.Controller().GetCostAnalysis(start.AddYears(-1), start.AddYears(-1));
        database.Reads.Clear();

        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var elapsed = Stopwatch.StartNew();
        var result = await database.Controller().GetCostAnalysis(start, start.AddDays(days));
        elapsed.Stop();
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;

        output.WriteLine(
            $"Cost report over 100,000 readings on {provider}: {database.Reads.Count} query, " +
            $"{database.Reads.Sum()} row reads, {allocated / 1024:N0} KiB allocated, {elapsed.ElapsedMilliseconds} ms");
        var report = Json(result);
        ((decimal)report["totalCost"]!).Should().BeApproximately(6000m, 0.000001m);
        report["dailyCosts"]!.AsArray().Should().HaveCount(days);
        // The last read finds the end of the result.
        database.Reads.Sum().Should().BeLessThanOrEqualTo(days + 1);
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
                .Select(i => Reading(database.Heater,
                    hour.AddHours(-48).AddMinutes(i * (60 / readingsPerHour)), 1m / readingsPerHour))
                .ToArray());

            var forecast = Json(await database.Controller().GetEnergyForecast(24));

            // 1 kWh every hour. Energy is stored with four decimals, so 60 readings add up to 1.002.
            ((decimal?)forecast["predictedConsumption"]).Should()
                .BeApproximately(24m, 24m * 0.002m, $"{readingsPerHour} readings an hour carry the same energy");
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Forecast_FollowsTheEnergyUsedAtEachUtcHour(string provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider);
        var hour = await CurrentHourAsync();
        await database.AddAsync(Enumerable.Range(1, 72)
            .Select(hoursAgo => hour.AddHours(-hoursAgo))
            .Select(timestamp => Reading(database.Heater, timestamp, timestamp.Hour / 10m))
            // The hour in progress is incomplete, so it must not count.
            .Append(Reading(database.Heater, hour, 100m))
            // Older than the baseline.
            .Append(Reading(database.Heater, hour.AddDays(-7).AddTicks(-1), 100m))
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
                .Select(ago => Reading(database.Heater, hour.AddHours(-ago), 1m))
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

    private static DeviceEnergyConsumption Reading(int deviceId, DateTime timestamp, decimal kwh, decimal cost = 0m) => new()
    {
        SmartHomeDeviceId = deviceId,
        MeasurementTimestamp = timestamp,
        PowerConsumptionKilowattHours = kwh,
        CostEstimate = cost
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

    private sealed class SqlServerDataAttribute : DataAttribute
    {
        public static readonly string? Connection = Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION");

        public SqlServerDataAttribute()
        {
            if (string.IsNullOrEmpty(Connection))
            {
                Skip = "TEST_SQLSERVER_CONNECTION is not set.";
            }
        }

        public override IEnumerable<object[]> GetData(MethodInfo testMethod) => [["SqlServer"]];
    }

    /// <summary>An empty database with two devices, removed at the end of the test.</summary>
    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly string _provider;
        private readonly SqliteConnection _sqlite = new("DataSource=:memory:");

        private TestDatabase(string provider)
        {
            _provider = provider;
            var options = new DbContextOptionsBuilder<SmartHomeDbContext>()
                .AddInterceptors(new RowReadCounter(Reads));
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

        public EnergyController Controller()
        {
            Context.ChangeTracker.Clear();
            return new EnergyController(Context, NullLogger<EnergyController>.Instance)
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

    private sealed class RowReadCounter(List<int> reads) : DbCommandInterceptor
    {
        public override InterceptionResult DataReaderClosing(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            reads.Add(eventData.ReadCount);
            return result;
        }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            reads.Add(eventData.ReadCount);
            return ValueTask.FromResult(result);
        }
    }
}

/// <summary>Runs alone, because it measures the allocations of the whole process.</summary>
[CollectionDefinition(nameof(EnergyReportQueryTests), DisableParallelization = true)]
public sealed class EnergyReportQueryCollection;

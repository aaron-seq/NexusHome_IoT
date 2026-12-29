using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;
using Xunit.Abstractions;

namespace NexusHome.IoT.Tests.Integration;

/// <summary>
/// Combining old readings into hourly ones deletes measurements for good, so each
/// test compares what the application reports before and after. It runs as a whole
/// on real databases, and is started again to change a setting.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "EnergyRetention")]
public sealed class EnergyRetentionTests(ITestOutputHelper output)
{
    private const string Meter = "meter-1";
    private static readonly DateTime Evening = DateTime.UtcNow.Date.AddDays(-40).AddHours(22);

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task OldReadings_BecomeHourly_AndEveryReportStaysTheSame(string provider)
    {
        await using var database = new Database(provider);
        string before, forecastBefore;
        int young;
        var recentStart = DateTime.UtcNow.Date.AddDays(-9);
        var lastSevenDays = DateTime.UtcNow.AddDays(-7).AddHours(1);
        await using (var app = await database.StartAsync())
        {
            // Four hours past midnight, a reading a minute, with ten minutes missing.
            await database.AddAsync(Meter, Enumerable.Range(0, 240).Where(i => i is < 80 or >= 90)
                .Select(i => Measured(Evening.AddMinutes(i), 1, (1 + i % 7 + i / 60 * 8) / 1024m)));
            // Seven minutes long, so some run into the next hour, and one into the next day.
            await database.AddAsync("lamp", Enumerable.Range(0, 30)
                .Select(i => Measured(Evening.AddMinutes(3 + 7 * i), 7, (1 + i % 5) / 512m)));
            // Changed from legacy readings to intervals during the first hour.
            await database.AddAsync("old-meter", Enumerable.Range(0, 36)
                .Select(i => Legacy(Evening.AddMinutes(5 * i), (1 + i % 3) / 16m))
                .Concat(Enumerable.Range(0, 10).Select(i => Measured(Evening.AddMinutes(i), 1, 1 / 256m))));
            // The same for each day, so that the forecast does not depend on when the test runs.
            await database.AddAsync("recent-meter", Enumerable.Range(0, 9 * 144)
                .Select(i => recentStart.AddMinutes(10 * i))
                .Select(start => Measured(start, 10, (1 + start.Hour) / 256m)));
            before = await ReadReportsAsync(app);
            forecastBefore = await ReadForecastAsync(app);
            young = (await database.ReadAsync("recent-meter")).Count(e => e.MeasurementTimestamp >= lastSevenDays);
        }

        await using var combining = await database.StartAsync(days: 7, dryRun: false);
        await combining.WaitForPassAsync();

        using var all = new AssertionScope();
        (await ReadReportsAsync(combining)).Should().Be(before);
        (await ReadForecastAsync(combining)).Should().Be(forecastBefore);
        (await database.ReadAsync(Meter)).Select(Span).Should().Equal(
            "22:00-23:00", "23:00-23:20", "23:30-00:00", "00:00-01:00", "01:00-02:00");
        (await database.ReadAsync("lamp")).Select(Span).Should().Equal(
            "22:03-22:59", "22:59-23:06", "23:06-23:55", "23:55-00:02", "00:02-00:58", "00:58-01:05", "01:05-01:33");
        (await database.ReadAsync("old-meter")).Select(Span).Should().Equal(
            "22:00-", "22:00-22:10", "23:00-", "00:00-");
        var recent = await database.ReadAsync("recent-meter");
        recent.Count(e => e.MeasurementTimestamp >= lastSevenDays).Should().Be(young, "the last seven days stay as sent");
        recent.Count(e => e.MeasurementTimestamp < recentStart.AddDays(1)).Should().Be(24);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ProductionAndUse_StayApart(string provider)
    {
        await using var database = new Database(provider);
        string before;
        await using (var app = await database.StartAsync())
        {
            await database.AddAsync("heater", Hours(3));
            await database.AddAsync("roof", Hours(2), DeviceCategory.SolarPanelSystem);
            await database.AddAsync("battery", Hours(1), DeviceCategory.BatteryStorageSystem);
            before = await ReadPeriodAsync(app, Evening, Evening.AddHours(3));
        }

        await using var combining = await database.StartAsync(days: 30, dryRun: false);
        await combining.WaitForPassAsync();
        var report = await combining.Client.GetFromJsonAsync<JsonObject>(
            $"/api/Energy/consumption?from={Evening:O}&to={Evening.AddHours(3):O}");

        using var all = new AssertionScope();
        (await ReadPeriodAsync(combining, Evening, Evening.AddHours(3))).Should().Be(before);
        (await database.ReadAsync("roof")).Select(Span).Should().Equal("22:00-23:00", "23:00-00:00");
        ((decimal?)report!["totalConsumption"]).Should().Be(180 / 64m);
        ((decimal?)report["production"]?[0]?["energy"]).Should().Be(120 / 64m);
        ((decimal?)report["batteries"]?[0]?["energy"]).Should().Be(60 / 64m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task CombinedReading_KeepsItsTotalAndTheAverageOfItsMeasurements(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            var first = Measured(Evening, 20, 0.1111111111m);
            (first.VoltageReading, first.CurrentReading) = (230m, 1m);
            var second = Measured(Evening.AddMinutes(20), 40, 0.2222222223m);
            (second.VoltageReading, second.CurrentReading) = (233m, 4m);
            await database.AddAsync(Meter, [second, first]);
        }

        await using var app = await database.StartAsync(days: 30, dryRun: false);
        await app.WaitForPassAsync();

        var reading = (await database.ReadAsync(Meter)).Should().ContainSingle().Subject;
        using var all = new AssertionScope();
        Span(reading).Should().Be("22:00-23:00");
        reading.PowerConsumptionKilowattHours.Should().Be(0.3333333334m);
        reading.VoltageReading.Should().Be(232m, "it lasted twice as long at 233 V");
        reading.CurrentReading.Should().Be(3m);
        var history = await app.Client.GetFromJsonAsync<JsonElement>(
            $"/api/Device/{Meter}/energy?from={Evening:O}&to={Evening.AddHours(1):O}");
        history.EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("powerConsumptionKwh").GetDecimal().Should().Be(0.3333333334m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task RepeatedAndLateIntervals_CountOnceAfterCombining(string provider)
    {
        await using var database = new Database(provider);
        await using (var app = await database.StartAsync())
        {
            await database.AddAsync(Meter, []);
            foreach (var minute in Enumerable.Range(0, 60).Where(i => i is < 20 or >= 30))
            {
                (await SendAsync(app, minute, 1)).Should().Be(HttpStatusCode.Accepted);
            }
        }

        await using (var app = await database.StartAsync(days: 30, dryRun: false))
        {
            await app.WaitForPassAsync();
            using var all = new AssertionScope();
            (await SendAsync(app, 5, 1)).Should().Be(HttpStatusCode.Conflict, "that minute is counted already");
            (await SendAsync(app, 15, 10)).Should().Be(HttpStatusCode.Conflict, "part of it is counted already");
            (await database.ReadAsync(Meter)).Select(Span).Should().Equal("22:00-22:20", "22:30-23:00");
            (await SendAsync(app, 20, 10)).Should().Be(HttpStatusCode.Accepted, "nobody has counted the missing minutes");
            (await TotalAsync(database)).Should().BeApproximately(1m, 0.00000001m);
        }

        await using (var app = await database.StartAsync(days: 30, dryRun: false))
        {
            await app.WaitForPassAsync();
            (await SendAsync(app, 20, 10)).Should().Be(HttpStatusCode.Conflict);
        }

        (await database.ReadAsync(Meter)).Select(Span).Should().Equal("22:00-23:00");
        (await TotalAsync(database)).Should().BeApproximately(1m, 0.00000001m);

        static async Task<HttpStatusCode> SendAsync(App app, int minute, int minutes)
        {
            var response = await app.Client.PostAsJsonAsync("/api/Device/telemetry", new
            {
                deviceId = Meter,
                interval = new { start = Evening.AddMinutes(minute), end = Evening.AddMinutes(minute + minutes), averageWatts = 1000 }
            });
            return response.StatusCode;
        }

        static async Task<decimal> TotalAsync(Database database) =>
            (await database.ReadAsync(Meter)).Sum(e => e.PowerConsumptionKilowattHours);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task LateIntervalDuringAPass_CountsOnce(string provider)
    {
        // Between the first look at a day and its transaction, and inside the transaction.
        foreach (var inside in new[] { false, true })
        {
            await using var database = new Database(provider);
            await using (await database.StartAsync())
            {
                await database.AddAsync(Meter, Hours(1).Where((_, minute) => minute is < 20 or >= 30));
            }

            var signedIn = new TaskCompletionSource<App>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<HttpResponseMessage>? late = null;
            async Task SendAsync()
            {
                late = (await signedIn.Task).Client.PostAsJsonAsync("/api/Device/telemetry", new
                {
                    deviceId = Meter,
                    interval = new { start = Evening.AddMinutes(20), end = Evening.AddMinutes(30), averageWatts = 937.5 }
                });
                // Inside the transaction it has to wait for the end of it.
                await Task.WhenAny(late, Task.Delay(1000));
            }

            await using var app = await database.StartAsync(days: 30, dryRun: false, services => services.AddInterceptor(
                inside ? new BatchHook(() => signedIn.Task, SendAsync) : new BatchHook(SendAsync, () => Task.CompletedTask)));
            signedIn.SetResult(app);
            var report = await app.WaitForPassAsync();

            late.Should().NotBeNull();
            (await late!).StatusCode.Should().Be(HttpStatusCode.Accepted);
            report.Should().EndWith("0 days failed");
            (await database.ReadAsync(Meter)).Sum(e => e.PowerConsumptionKilowattHours).Should().Be(60 / 64m);
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ReadingsOfAnotherSourceTariffOrQuality_StayApart(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            var readings = Hours(1).ToList();
            readings[10..20].ForEach(e => e.EnergySource = EnergySourceType.SolarGeneration);
            readings[30..40].ForEach(e => e.AppliedTariffRate = "night");
            readings[50..60].ForEach(e => e.PowerQualityIndicator = EnergyQuality.Poor);
            await database.AddAsync(Meter, readings);
        }

        await using var app = await database.StartAsync(days: 30, dryRun: false);
        await app.WaitForPassAsync();

        (await database.ReadAsync(Meter)).Select(Span).Should().Equal(
            "22:00-22:10", "22:10-22:20", "22:20-22:30", "22:30-22:40", "22:40-22:50", "22:50-23:00");
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ReadingsOfARemovedDevice_AreCombinedToo(string provider)
    {
        await using var database = new Database(provider);
        await using (var app = await database.StartAsync())
        {
            await database.AddAsync(Meter, Hours(1));
            (await app.Client.DeleteAsync($"/api/v1/SmartDevices/{Meter}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        await using var combining = await database.StartAsync(days: 30, dryRun: false);
        await combining.WaitForPassAsync();

        (await database.ReadAsync(Meter)).Select(Span).Should().Equal("22:00-23:00");
    }

    /// <summary>Its hours always have many readings, so each pass looks at all of its days.</summary>
    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task DeviceThatLeavesGaps_IsOnlyLookedAt(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            await database.AddAsync(Meter, Hours(2).Select(reading =>
            {
                reading.IntervalEnd = reading.MeasurementTimestamp.AddSeconds(58);
                return reading;
            }));
        }

        await using var app = await database.StartAsync(days: 30, dryRun: false);
        var report = await app.WaitForPassAsync();

        report.Should().Contain("added 0 readings");
        (await database.ReadAsync(Meter)).Should().HaveCount(120);
        app.Log.Lines.Any(line => line.Contains("SELECT") && line.Contains("EnergyConsumptions") && line.Contains("VoltageReading"))
            .Should().BeFalse("start, end and origin show that there is nothing to combine");
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task WithoutTheSetting_ReadingsStayAsSent(string provider)
    {
        await using var database = new Database(provider);
        await using var app = await database.StartAsync();
        await database.AddAsync(Meter, Hours(1));

        await using var again = await database.StartAsync(dryRun: false);
        await Task.Delay(TimeSpan.FromSeconds(3));

        (await database.ReadAsync(Meter)).Should().HaveCount(60);
        again.Log.Lines.Should().NotContain(line => line.StartsWith("Energy retention"));
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task DatabaseThatIsNotUpgraded_IsLeftAlone(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            await database.AddAsync(Meter, Hours(1));
        }

        // The next start runs this migration again, which fails because its table exists.
        await database.ExecuteAsync("DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%AddUserSessions'");
        await using var app = await database.StartAsync(days: 30, dryRun: false, signIn: false);
        using var client = app.CreateClient();
        (await client.GetAsync("/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        await Task.Delay(TimeSpan.FromSeconds(3));

        using var all = new AssertionScope();
        (await database.ReadAsync(Meter)).Should().HaveCount(60);
        app.Log.Lines.Should().NotContain(line => line.StartsWith("Energy retention"));
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task DryRun_IsTheDefaultAndOnlyReports(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            await database.AddAsync(Meter, Hours(3));
        }

        await using var app = await database.StartAsync(days: 30);
        var report = await app.WaitForPassAsync();

        report.Should().Contain("dry run").And.Contain("177 readings").And.Contain("3 others");
        (await database.ReadAsync(Meter)).Should().HaveCount(180);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task FailedBatch_IsUndoneAsAWhole_AndDoneByTheNextPass(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            foreach (var day in Enumerable.Range(0, 3))
            {
                await database.AddAsync(Meter, Hours(2, Evening.AddDays(day)));
            }
        }

        await using (var app = await database.StartAsync(days: 30, dryRun: false,
            services => services.AddInterceptor(new FailingDelete(afterCommands: 1))))
        {
            await app.WaitForPassAsync();
            using var all = new AssertionScope();
            (await RowsPerDayAsync()).Order().Should().Equal(2, 2, 120);
            (await EnergyPerDayAsync()).Should().AllBeEquivalentTo(120 / 64m);
        }

        await using var next = await database.StartAsync(days: 30, dryRun: false);
        await next.WaitForPassAsync();

        (await RowsPerDayAsync()).Should().Equal(2, 2, 2);
        (await EnergyPerDayAsync()).Should().AllBeEquivalentTo(120 / 64m);

        async Task<List<int>> RowsPerDayAsync() => (await database.ReadAsync(Meter))
            .GroupBy(e => e.MeasurementTimestamp.Date).Select(day => day.Count()).ToList();

        async Task<List<decimal>> EnergyPerDayAsync() => (await database.ReadAsync(Meter))
            .GroupBy(e => e.MeasurementTimestamp.Date).Select(day => day.Sum(e => e.PowerConsumptionKilowattHours)).ToList();
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task TwoWorkers_CountEachReadingOnce(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            foreach (var day in Enumerable.Range(0, 5))
            {
                await database.AddAsync(Meter, Hours(2, Evening.AddDays(day)));
            }
        }

        var apps = await Task.WhenAll(
            database.StartAsync(days: 30, dryRun: false), database.StartAsync(days: 30, dryRun: false));
        try
        {
            await Task.WhenAll(apps.Select(app => app.WaitForPassAsync()));
        }
        finally
        {
            foreach (var app in apps)
            {
                await app.DisposeAsync();
            }
        }

        var readings = await database.ReadAsync(Meter);
        readings.Should().HaveCount(10).And.OnlyContain(e => e.PowerConsumptionKilowattHours == 60 / 64m);
    }

    [Theory]
    [InlineData("6")]
    [InlineData("0")]
    [InlineData("-30")]
    [InlineData("3651")]
    public async Task DaysOutsideTheLimits_StopTheStart(string days)
    {
        await using var database = new Database("Sqlite");

        var start = () => database.StartAsync(settings: new() { ["EnergyRetention:RawReadingDays"] = days });

        await start.Should().ThrowAsync<Exception>().WithMessage("*RawReadingDays*");
        database.Exists.Should().BeFalse("a wrong setting must stop the start before the database is upgraded");
    }

    /// <summary>
    /// Ten meters, once a minute for three days. Stops the application in the middle, and uses the
    /// API while the rest is combined. The numbers are for people to compare; only a wait that
    /// a caller would notice fails the test.
    /// </summary>
    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ThreeDaysOfReadings_AreCombinedWhileTheApiAnswers(string provider)
    {
        const int rows = 10 * 3 * 24 * 60;
        const int combinedRows = 10 * 3 * 24;
        await using var database = new Database(provider);
        var start = DateTime.UtcNow.Date.AddDays(-60);
        string before, sizes;
        await using (var app = await database.StartAsync())
        {
            await database.AddAsync("live-meter", []);
            foreach (var i in Enumerable.Range(0, 10))
            {
                await database.AddAsync($"meter-{i}", []);
            }

            await database.AddHistoryAsync(start, 3 * 24 * 60, "minute");
            (await database.CountAsync()).Should().Be(rows);
            before = await ReadMonthAsync(app, start);
            sizes = $"before: {await MeasureAsync(database, app, start)}";
        }

        await using (var app = await database.StartAsync(days: 7, dryRun: false))
        {
            var waited = Stopwatch.StartNew();
            while (await database.CountAsync() == rows && waited.Elapsed < TimeSpan.FromMinutes(1))
            {
                await Task.Delay(50);
            }
        }

        (await database.CountAsync()).Should().BeInRange(combinedRows + 1, rows - 1, "the application stopped in the middle");
        var slowest = new Dictionary<string, double> { ["report interval"] = 0, ["cost report"] = 0 };
        var requests = 0;
        var transactions = new TransactionTimes();
        await using (var app = await database.StartAsync(days: 7, dryRun: false, services => services.AddInterceptor(transactions)))
        {
            (await ReadMonthAsync(app, start)).Should().Be(before);
            var pass = app.WaitForPassAsync(TimeSpan.FromMinutes(5));
            for (var second = DateTime.UtcNow.Date.AddDays(-1); !pass.IsCompleted; second = second.AddSeconds(1), requests += 2)
            {
                await TimeAsync("report interval", () => app.Client.PostAsJsonAsync("/api/Device/telemetry",
                    new { deviceId = "live-meter", interval = new { start = second, end = second.AddSeconds(1), averageWatts = 1000 } }));
                await TimeAsync("cost report", () => app.Client.GetAsync($"/api/Energy/cost?from={start:O}&to={start.AddDays(1):O}"));
                await Task.Delay(20);
            }

            output.WriteLine($"Energy retention on {provider}: {await pass}, {transactions}");
            (await ReadMonthAsync(app, start)).Should().Be(before);
            sizes += $"; after: {await MeasureAsync(database, app, start)}";
        }

        output.WriteLine($"Energy retention on {provider}: {rows:N0} readings, {sizes}; {await database.CompactAsync()}");
        output.WriteLine($"Energy retention on {provider}: {requests} requests meanwhile, slowest " +
            string.Join(", ", slowest.Select(s => $"{s.Key} {s.Value:N0} ms")));
        (await database.ReadAsync("meter-3")).Should().HaveCount(combinedRows / 10);
        slowest.Values.Should().OnlyContain(milliseconds => milliseconds < 5000);

        async Task TimeAsync(string name, Func<Task<HttpResponseMessage>> request)
        {
            var elapsed = Stopwatch.StartNew();
            using var response = await request();
            response.IsSuccessStatusCode.Should().BeTrue($"{name} got {response.StatusCode}");
            slowest[name] = Math.Max(slowest[name], elapsed.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>Whoever writes meanwhile may have to wait for the longest transaction.</summary>
    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ADayWithAReadingEachSecond_TakesATransactionForEachHour(string provider)
    {
        await using var database = new Database(provider);
        await using (await database.StartAsync())
        {
            await database.AddAsync("meter-0", []);
            await database.AddHistoryAsync(DateTime.UtcNow.Date.AddDays(-40), 86_400, "second");
        }

        var transactions = new TransactionTimes();
        await using var app = await database.StartAsync(days: 30, dryRun: false, services => services.AddInterceptor(transactions));
        var report = await app.WaitForPassAsync(TimeSpan.FromMinutes(2));

        output.WriteLine($"Energy retention on {provider}, a reading a second: {report}, {transactions}");
        (await database.ReadAsync("meter-0")).Should().HaveCount(24);
        transactions.Committed.Should().HaveCountGreaterThanOrEqualTo(24);
    }

    private static async Task<string> MeasureAsync(Database database, App app, DateTime start)
    {
        var fastest = double.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var elapsed = Stopwatch.StartNew();
            await ReadMonthAsync(app, start);
            fastest = Math.Min(fastest, elapsed.Elapsed.TotalMilliseconds);
        }

        var size = await database.UsedKilobytesAsync();
        return $"{size:N0} KB used, both reports over the month {fastest:N0} ms, {await database.BackUpAsync()}";
    }

    private static Task<string> ReadMonthAsync(App app, DateTime start) => ReadPeriodAsync(app, start, start.AddDays(30));

    /// <summary>The reports over periods that start and end at a full hour (UTC).</summary>
    private static async Task<string> ReadReportsAsync(App app)
    {
        var midnight = Evening.AddHours(2);
        var periods = Enumerable.Range(0, 4).Select(hour => (Evening.AddHours(hour), Evening.AddHours(hour + 1)))
            .Append((midnight.AddDays(-1), midnight))
            .Append((midnight, midnight.AddDays(1)))
            .Append((Evening.AddDays(-1), DateTime.UtcNow.Date.AddDays(-1)));
        var reports = new List<string>();
        foreach (var (from, to) in periods)
        {
            reports.Add(await ReadPeriodAsync(app, from, to));
        }

        return string.Join(Environment.NewLine, reports);
    }

    private static async Task<string> ReadPeriodAsync(App app, DateTime from, DateTime to)
    {
        var period = $"from={from:O}&to={to:O}";
        var consumption = await app.Client.GetFromJsonAsync<JsonObject>($"/api/Energy/consumption?{period}");
        consumption!.Remove("timestamp").Should().BeTrue();
        var cost = await app.Client.GetFromJsonAsync<JsonObject>($"/api/Energy/cost?{period}");
        return Rounded(consumption) + Environment.NewLine + Rounded(cost!);
    }

    private static async Task<string> ReadForecastAsync(App app)
    {
        var forecast = (await app.Client.GetFromJsonAsync<JsonObject>("/api/Energy/forecast?hours=24"))!;
        ((decimal)forecast["predictedConsumption"]!).Should().BePositive();
        // Not hoursWithReadings, which changes when the next hour begins during the test.
        return $"{Math.Round((decimal)forecast["predictedConsumption"]!, 9):G29} kWh, {forecast["devicesLeftOut"]} left out";
    }

    /// <summary>JSON whose numbers do not show the order in which they were added.</summary>
    private static string Rounded(JsonNode node) => node switch
    {
        JsonObject item => $"{{{string.Join(", ", item.Select(p => $"{p.Key}: {(p.Value is null ? "null" : Rounded(p.Value))}"))}}}",
        JsonArray items => $"[{string.Join(", ", items.Select(item => Rounded(item!)))}]",
        _ => node.GetValueKind() == JsonValueKind.Number
            ? Math.Round((decimal)node, 12).ToString("G29", CultureInfo.InvariantCulture)
            : node.ToJsonString()
    };

    /// <summary>Such as 22:00-23:00. A legacy reading has no end.</summary>
    private static string Span(DeviceEnergyConsumption reading) => $"{reading.MeasurementTimestamp:HH:mm}-{reading.IntervalEnd:HH:mm}";

    private static IEnumerable<DeviceEnergyConsumption> Hours(int hours, DateTime? start = null) =>
        Enumerable.Range(0, 60 * hours).Select(i => Measured((start ?? Evening).AddMinutes(i), 1, 1 / 64m));

    // Binary fractions add up to the same total in any order, also on SQLite.
    private static DeviceEnergyConsumption Measured(DateTime start, int minutes, decimal kwh)
    {
        var reading = Legacy(start, kwh);
        reading.IntervalEnd = start.AddMinutes(minutes);
        return reading;
    }

    /// <summary>A reading as stored before readings had an interval.</summary>
    private static DeviceEnergyConsumption Legacy(DateTime timestamp, decimal kwh) => new()
    {
        MeasurementTimestamp = timestamp,
        PowerConsumptionKilowattHours = kwh
    };

    /// <summary>A database that outlives the applications started on it, removed at the end of the test.</summary>
    private sealed class Database(string provider) : IAsyncDisposable
    {
        private readonly string _file = Path.Combine(Path.GetTempPath(), $"retention-{Guid.NewGuid():N}.db");
        private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";

        private string Connection => provider == "SqlServer"
            ? new SqlConnectionStringBuilder(SqlServerDataAttribute.Connection)
            {
                InitialCatalog = Path.GetFileNameWithoutExtension(_file)
            }.ConnectionString
            : $"Data Source={_file}";

        public bool Exists => File.Exists(_file);

        public async Task<App> StartAsync(int? days = null, bool? dryRun = null, Action<IServiceCollection>? configure = null,
            Dictionary<string, string>? settings = null, bool signIn = true)
        {
            settings ??= [];
            settings["Database:Provider"] = provider;
            settings["ConnectionStrings:DefaultConnection"] = Connection;
            settings["InitialAdmin:Password"] = _adminPassword;
            settings["EnergyPrice:PerKwh"] = "0.125";
            settings["EnergyPrice:Currency"] = "EUR";
            if (days != null)
            {
                settings["EnergyRetention:RawReadingDays"] = $"{days}";
            }

            if (dryRun != null)
            {
                settings["EnergyRetention:DryRun"] = $"{dryRun}";
            }

            var app = new App(settings, configure);
            if (signIn)
            {
                await app.SignInAsync(_adminPassword);
            }

            return app;
        }

        /// <summary>Stores readings for a device, which is registered if it is new.</summary>
        public async Task AddAsync(string deviceId, IEnumerable<DeviceEnergyConsumption> readings, DeviceCategory type = default)
        {
            await using var context = CreateContext();
            var device = await context.SmartDevices.SingleOrDefaultAsync(d => d.UniqueDeviceIdentifier == deviceId)
                ?? new SmartHomeDevice { UniqueDeviceIdentifier = deviceId, DeviceFriendlyName = deviceId, DeviceType = type };
            context.Update(device);
            context.AddRange(readings.Select(reading =>
            {
                reading.SmartHomeDevice = device;
                return reading;
            }));
            await context.SaveChangesAsync();
        }

        /// <summary>
        /// A reading each minute or second, for the devices called meter-0 to meter-9. Each uses a
        /// different amount, and twice as much in one hour, so that no report has to choose among equals.
        /// </summary>
        public async Task AddHistoryAsync(DateTime start, int count, string unit)
        {
            await using var context = CreateContext();
            context.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            var numbers = provider == "SqlServer"
                ? $"(SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)"
                : $"(WITH RECURSIVE counter(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM counter WHERE i < {count - 1}) SELECT i FROM counter)";
            string Time(int offset) => provider == "SqlServer"
                ? $"DATEADD({unit}, numbers.i + {offset}, {{0}})"
                : $"strftime('%Y-%m-%d %H:%M:%S', {{0}}, (numbers.i + {offset}) || ' {unit}s')";
            var sql = "INSERT INTO EnergyConsumptions (SmartHomeDeviceId, PowerConsumptionKilowattHours, CalculatedCostAmount, " +
                "MeasurementTimestamp, IntervalEnd, VoltageReading, CurrentReading, PowerFactorReading, FrequencyReading, " +
                "EnergySource, CarbonFootprintGrams, PowerQualityIndicator, CreatedAt, UpdatedAt, IsActive) " +
                "SELECT devices.Id, (16 + devices.Id) * 0.0009765625 * CASE WHEN numbers.i / 60 = 100 THEN 2 ELSE 1 END, " +
                $"0.00390625, {Time(0)}, {Time(1)}, " +
                $"230, 4, 0.95, 50, 0, 0, 0, {{0}}, {{0}}, 1 FROM SmartDevices devices CROSS JOIN {numbers} numbers " +
                "WHERE devices.UniqueDeviceIdentifier LIKE 'meter-%' ORDER BY numbers.i, devices.Id";
            await context.Database.ExecuteSqlRawAsync(sql, start);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var context = CreateContext();
            await context.Database.ExecuteSqlRawAsync(sql);
        }

        public async Task<List<DeviceEnergyConsumption>> ReadAsync(string deviceId)
        {
            await using var context = CreateContext();
            return await context.EnergyConsumptions.AsNoTracking()
                .Where(e => e.SmartHomeDevice.UniqueDeviceIdentifier == deviceId)
                .OrderBy(e => e.MeasurementTimestamp).ThenBy(e => e.IntervalEnd)
                .ToListAsync();
        }

        public async Task<int> CountAsync()
        {
            await using var context = CreateContext();
            return await context.EnergyConsumptions.CountAsync(e => e.SmartHomeDevice.UniqueDeviceIdentifier != "live-meter");
        }

        public async Task<long> UsedKilobytesAsync()
        {
            await using var context = CreateContext();
            return await context.Database.SqlQueryRaw<long>(provider == "SqlServer"
                ? "SELECT SUM(used_page_count) * 8 AS Value FROM sys.dm_db_partition_stats WHERE object_id = OBJECT_ID('EnergyConsumptions')"
                : """
                  SELECT (page_count - freelist_count) * page_size / 1024 AS Value
                  FROM pragma_page_count, pragma_freelist_count, pragma_page_size
                  """).SingleAsync();
        }

        /// <summary>Backs up as SETUP.md says, and checks that the copy of a SQLite file has every reading.</summary>
        public async Task<string> BackUpAsync()
        {
            await using var context = CreateContext();
            var elapsed = Stopwatch.StartNew();
            long kilobytes;
            if (provider == "SqlServer")
            {
                await context.Database.ExecuteSqlRawAsync(
                    "DECLARE @name sysname = DB_NAME(); BACKUP DATABASE @name TO DISK = N'NUL' WITH COPY_ONLY");
                elapsed.Stop();
                kilobytes = await context.Database.SqlQueryRaw<long>(
                    """
                    SELECT TOP 1 CONVERT(bigint, backup_size) / 1024 AS Value FROM msdb.dbo.backupset
                    WHERE database_name = DB_NAME() ORDER BY backup_set_id DESC
                    """).SingleAsync();
            }
            else
            {
                var copy = $"{_file}.copy";
                await context.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", copy);
                elapsed.Stop();
                kilobytes = new FileInfo(copy).Length / 1024;
                await using (var restored = new SmartHomeDbContext(
                    new DbContextOptionsBuilder<SmartHomeDbContext>().UseSqlite($"Data Source={copy};Pooling=False").Options))
                {
                    (await restored.EnergyConsumptions.CountAsync()).Should().Be(await context.EnergyConsumptions.CountAsync());
                }

                File.Delete(copy);
            }

            return $"backup {kilobytes:N0} KB in {elapsed.ElapsedMilliseconds:N0} ms";
        }

        /// <summary>Gives back the space of deleted readings as SETUP.md says.</summary>
        public async Task<string> CompactAsync()
        {
            await using var context = CreateContext();
            var sql = provider == "SqlServer" ? "ALTER INDEX ALL ON EnergyConsumptions REBUILD" : "VACUUM";
            var elapsed = Stopwatch.StartNew();
            await context.Database.ExecuteSqlRawAsync(sql);
            elapsed.Stop();
            return $"{sql} in {elapsed.ElapsedMilliseconds:N0} ms leaves {await UsedKilobytesAsync():N0} KB used, {await BackUpAsync()}";
        }

        private SmartHomeDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<SmartHomeDbContext>();
            return new SmartHomeDbContext((provider == "SqlServer"
                ? options.UseSqlServer(Connection)
                : options.UseSqlite(Connection)).Options);
        }

        public async ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            await using var context = CreateContext();
            await context.Database.EnsureDeletedAsync();
            // The API copies a SQLite file before it upgrades it.
            foreach (var copy in Directory.GetFiles(Path.GetTempPath(), $"{Path.GetFileNameWithoutExtension(_file)}.before-*"))
            {
                File.Delete(copy);
            }
        }
    }

    private sealed class App(Dictionary<string, string> settings, Action<IServiceCollection>? configure) : WebApplicationFactory<Program>
    {
        public LineLog Log { get; } = new();

        public HttpClient Client { get; private set; } = null!;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Production has no demo data and no simulated readings.
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Redis", string.Empty);
            builder.UseSetting("JwtAuthentication:SecretKey", "integration-test-signing-key-not-used-in-production");
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("RateLimit:PermitLimit", "1000000");
            // Nothing listens on this port, so the tests never reach a real broker.
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", "1");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(new LoggerFactory([Log])));
                configure?.Invoke(services);
            });
        }

        public async Task SignInAsync(string password)
        {
            Client = CreateClient();
            var response = await Client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "admin", password });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        }

        /// <summary>Waits until the application has gone through the old readings, and returns what it logged.</summary>
        public async Task<string> WaitForPassAsync(TimeSpan? timeout = null)
        {
            var waited = Stopwatch.StartNew();
            string? line;
            while ((line = Log.Lines.FirstOrDefault(l => l.StartsWith("Energy retention") && l.Contains("finished"))) == null
                && waited.Elapsed < (timeout ?? TimeSpan.FromSeconds(20)))
            {
                await Task.Delay(50);
            }

            line.Should().NotBeNull("the application goes through the old readings after a start");
            return line!;
        }
    }

    /// <summary>Fails one command that deletes readings, as if the connection broke in the middle of a batch.</summary>
    private sealed class FailingDelete(int afterCommands) : DbCommandInterceptor
    {
        private int _commands;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("DELETE FROM") && command.CommandText.Contains("EnergyConsumptions")
                && Interlocked.Increment(ref _commands) == afterCommands + 1
                ? throw new InvalidOperationException("The test stops here.")
                : new(result);
    }

    /// <summary>Does something before the first transaction that combines readings, and before that deletes them.</summary>
    private sealed class BatchHook(Func<Task> beforeTransaction, Func<Task> beforeDelete) : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private bool _started, _transaction, _deleted;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Only the worker looks for hours with more than one reading.
            _started |= command.CommandText.Contains("HAVING");
            if (_transaction && !_deleted && command.CommandText.Contains("DELETE FROM"))
            {
                _deleted = true;
                await beforeDelete();
            }

            return result;
        }

        async ValueTask<InterceptionResult<DbTransaction>> IDbTransactionInterceptor.TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken)
        {
            // A request that writes has changed something before it starts a transaction.
            if (_started && !_transaction && !eventData.Context!.ChangeTracker.HasChanges())
            {
                _transaction = true;
                await beforeTransaction();
            }

            return result;
        }
    }

    /// <summary>How long each transaction kept others from writing.</summary>
    private sealed class TransactionTimes : DbTransactionInterceptor
    {
        private readonly ConcurrentDictionary<Guid, long> _started = [];

        public ConcurrentBag<TimeSpan> Committed { get; } = [];

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            _started[eventData.TransactionId] = Stopwatch.GetTimestamp();
            return new(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (_started.TryRemove(eventData.TransactionId, out var started))
            {
                Committed.Add(Stopwatch.GetElapsedTime(started));
            }

            return Task.CompletedTask;
        }

        public override string ToString() => $"{Committed.Count} transactions, the longest {Committed.Max().TotalMilliseconds:N0} ms";
    }

    private sealed class LineLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}

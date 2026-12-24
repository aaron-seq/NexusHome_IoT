using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Core.Domain;
using Xunit;
using static NexusHome.IoT.Tests.Integration.Controllers.TelemetryIntervalTests;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Costs are the stored energy times the price that is set now, for each day of the caller's time zone.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "EnergyController")]
public sealed class EnergyCostReportTests
{
    private const string Meter = "cost-report-meter-01";
    private static readonly DateTime Noon = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Costs_AreTheStoredEnergyTimesThePrice(string provider)
    {
        await using var app = await TestApp.StartAsync(provider, Price("0.30", "eur"));
        // Earlier versions stored a cost with each reading.
        var measured = Measured(Noon, 2m);
        measured.CalculatedCostAmount = 0.24m;
        var legacy = Measured(Noon.AddDays(1), 10m);
        (legacy.IntervalEnd, legacy.CalculatedCostAmount) = (null, 1.2m);
        await AddAsync(app, measured, legacy, Measured(Noon.AddDays(2), 0m));
        var sent = await app.SendAsync(Meter, Noon.AddDays(1), Noon.AddDays(1).AddHours(1), 1000);

        var report = await ReadCostAsync(app, "from=2026-03-01&to=2026-03-04");
        var history = await app.Client.GetStringAsync($"/api/Device/{Meter}/energy?from=2026-03-01&to=2026-03-04");

        using var all = new AssertionScope();
        sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
        report.Select(property => property.Key).Should().BeEquivalentTo(
            "currency", "pricePerKwh", "totalCost", "legacyCost", "dailyCosts", "period");
        ((string?)report["currency"]).Should().Be("EUR");
        ((decimal?)report["pricePerKwh"]).Should().Be(0.30m);
        ((decimal?)report["totalCost"]).Should().Be(3.9m);
        ((decimal?)report["legacyCost"]).Should().Be(3m);
        report["dailyCosts"]!.AsArray()
            .Select(day => ((string?)day!["date"], (decimal?)day["consumption"], (decimal?)day["cost"], (decimal?)day["legacyCost"]))
            .Should().Equal(("2026-03-01", 2m, 0.6m, 0m), ("2026-03-02", 11m, 3.3m, 3m), ("2026-03-03", 0m, 0m, 0m));
        history.Should().Contain("powerConsumptionKwh").And.NotContainEquivalentOf("cost");
        await using var context = app.CreateContext();
        (await context.EnergyConsumptions.OrderByDescending(e => e.Id).Select(e => e.CalculatedCostAmount).FirstAsync()).Should().Be(0m);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task WithoutAPrice_ThereIsEnergyButNoCost(string provider)
    {
        // Compose passes on settings without a value.
        await using var app = await TestApp.StartAsync(provider, Price("", ""));
        await AddAsync(app, Measured(Noon, 2m));

        var report = await ReadCostAsync(app, "from=2026-03-01&to=2026-03-02");

        using var all = new AssertionScope();
        report.Select(property => property.Key).Should().BeEquivalentTo("dailyCosts", "period");
        var day = report["dailyCosts"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        day.Select(property => property.Key).Should().BeEquivalentTo("date", "consumption", "meterConsumption");
        ((decimal?)day["consumption"]).Should().Be(2m);
    }

    [Fact]
    public async Task PriceInASmallCurrency_IsAccepted()
    {
        await using var app = await TestApp.StartAsync("Sqlite", Price("2500", "VND"));
        await AddAsync(app, Measured(Noon, 2m));

        var report = await ReadCostAsync(app, "from=2026-03-01&to=2026-03-02");

        ((decimal?)report["totalCost"]).Should().Be(5000m);
    }

    [Theory]
    [InlineData("-0.01", "EUR", "PerKwh")]
    [InlineData("1000000.01", "EUR", "PerKwh")]
    [InlineData("0,30", "EUR", "PerKwh")]
    [InlineData("cheap", "EUR", "PerKwh")]
    [InlineData("", "EUR", "PerKwh")]
    [InlineData("0.30", "", "Currency")]
    [InlineData("0.30", "ZZZ", "Currency")]
    [InlineData("0.30", "€", "Currency")]
    public async Task BadPrice_StopsTheStartAndNamesTheSetting(string perKwh, string currency, string setting)
    {
        await using var app = new TestApp("Sqlite", Price(perKwh, currency));

        var start = app.SignInAsync;

        await start.Should().ThrowAsync<Exception>().WithMessage($"*EnergyPrice*{setting}*");
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Day_StartsAtLocalMidnight(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        // 2 March, 00:00 in India.
        var midnight = new DateTime(2026, 3, 1, 18, 30, 0, DateTimeKind.Utc);
        await AddAsync(app,
            Measured(midnight.AddDays(-1).AddTicks(-1), 100m),
            Measured(midnight.AddDays(-1), 1m),
            Measured(midnight.AddTicks(-1), 2m),
            Measured(midnight, 4m),
            Measured(midnight.AddDays(1).AddTicks(-1), 8m),
            Measured(midnight.AddDays(1), 100m));

        var report = await ReadCostAsync(app, Query("2026-03-01T00:00+05:30", "2026-03-03T00:00+05:30", "Asia/Kolkata"));

        Days(report).Should().Equal(("2026-03-01", 3m), ("2026-03-02", 12m));
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task EachDayOfAZone_HasAllItsHours(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        // 1 kW without a break, so a day uses as many kWh as it has hours.
        DateTime[] starts = [new(2026, 3, 6, 0, 0, 0, DateTimeKind.Utc), new(2026, 3, 27, 0, 0, 0, DateTimeKind.Utc), new(2026, 10, 23, 0, 0, 0, DateTimeKind.Utc)];
        await AddAsync(app, starts.SelectMany(start => Enumerable.Range(0, 6 * 96)
            .Select(i => Measured(start.AddMinutes(15 * i), 0.25m))).ToArray());
        var periods = new (string? Zone, string From, string To, decimal[] Hours)[]
        {
            (null, "2026-03-08T00:00Z", "2026-03-11T00:00Z", [24, 24, 24]),
            ("Asia/Kolkata", "2026-03-08T00:00+05:30", "2026-03-11T00:00+05:30", [24, 24, 24]),
            // What Chrome calls the first one. Ubuntu keeps such names in a package that is not always there.
            ("Asia/Calcutta", "2026-03-08T00:00+05:30", "2026-03-11T00:00+05:30", [24, 24, 24]),
            ("Asia/Kathmandu", "2026-03-08T00:00+05:45", "2026-03-11T00:00+05:45", [24, 24, 24]),
            ("Etc/GMT+5", "2026-03-08T00:00-05:00", "2026-03-11T00:00-05:00", [24, 24, 24]),
            ("America/Argentina/Buenos_Aires", "2026-03-08T00:00-03:00", "2026-03-11T00:00-03:00", [24, 24, 24]),
            ("America/New_York", "2026-03-07T00:00-05:00", "2026-03-10T00:00-04:00", [24, 23, 24]),
            ("Europe/Berlin", "2026-03-28T00:00+01:00", "2026-03-31T00:00+02:00", [24, 23, 24]),
            ("Europe/Berlin", "2026-10-24T00:00+02:00", "2026-10-27T00:00+01:00", [24, 25, 24])
        };

        using var all = new AssertionScope();
        foreach (var (zone, from, to, hours) in periods)
        {
            var report = await ReadCostAsync(app, Query(from, to, zone));

            var firstDay = DateOnly.Parse(from[..10], CultureInfo.InvariantCulture);
            Days(report).Should().Equal(hours.Select((kwh, i) => (firstDay.AddDays(i).ToString("O"), kwh)), $"{zone} from {from}");
        }
    }

    [Fact]
    public async Task NameThatIsNoTimeZone_Gets400()
    {
        await using var app = await TestApp.StartAsync("Sqlite");
        string[] names =
        [
            "", " ", "Mars/Olympus_Mons", "Asia", "Asia/", "India Standard Time", @"Asia\Kolkata", "Asia/Kolkata\n",
            "../../../etc/hostname", "../../../dev/zero", "/dev/zero", new string('A', 5000)
        ];

        foreach (var name in names)
        {
            // Reading /dev/zero as a time zone would never end.
            var response = await app.Client.GetAsync($"/api/Energy/cost?timeZone={Uri.EscapeDataString(name)}")
                .WaitAsync(TimeSpan.FromSeconds(10));

            await ShouldRefuseAsync(response, "timeZone", name[..Math.Min(name.Length, 30)]);
        }
    }

    [Theory]
    [InlineData("from=2025-01-01&to=2026-01-04")]
    [InlineData("from=2020-01-01")]
    public async Task TooLongPeriod_Gets400(string period)
    {
        await using var app = await TestApp.StartAsync("Sqlite");

        var response = await app.Client.GetAsync($"/api/Energy/cost?{period}");

        await ShouldRefuseAsync(response, "from", period);
    }

    private static async Task ShouldRefuseAsync(HttpResponseMessage response, string field, string value)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "of '{0}'", value);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        problem!["errors"]!.AsObject().Select(error => error.Key).Should().Equal(field);
    }

    private static (string, string)[] Price(string perKwh, string currency) =>
        [("EnergyPrice:PerKwh", perKwh), ("EnergyPrice:Currency", currency)];

    private static string Query(string from, string to, string? zone) =>
        $"from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}" + (zone is null ? "" : $"&timeZone={Uri.EscapeDataString(zone)}");

    private static async Task<JsonObject> ReadCostAsync(TestApp app, string query) =>
        (await app.Client.GetFromJsonAsync<JsonObject>($"/api/Energy/cost?{query}"))!;

    private static IEnumerable<(string, decimal)> Days(JsonObject report) =>
        report["dailyCosts"]!.AsArray().Select(day => (day!["date"]!.GetValue<string>(), (decimal)day["consumption"]!));

    private static DeviceEnergyConsumption Measured(DateTime start, decimal kwh) => new()
    {
        MeasurementTimestamp = start,
        IntervalEnd = start.AddMinutes(15),
        PowerConsumptionKilowattHours = kwh
    };

    private static async Task AddAsync(TestApp app, params DeviceEnergyConsumption[] readings)
    {
        await app.RegisterAsync(Meter);
        await using var context = app.CreateContext();
        var device = await context.SmartDevices.SingleAsync();
        foreach (var reading in readings)
        {
            reading.SmartHomeDevice = device;
        }

        context.EnergyConsumptions.AddRange(readings);
        await context.SaveChangesAsync();
    }
}

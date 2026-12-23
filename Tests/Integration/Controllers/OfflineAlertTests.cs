using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// A device that stops reporting creates one alert, which people can list and acknowledge.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Alerts")]
public sealed class OfflineAlertTests : IDisposable
{
    private static readonly TimeSpan JustTooQuiet = TimeSpan.FromSeconds(301);
    private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
    private readonly TestClock _clock = new();
    private readonly SmartDeviceWebApplicationFactory _factory = new();
    // A real database file: the in-memory provider accepts queries that cannot become SQL.
    private readonly string _databaseFile = Path.Combine(Path.GetTempPath(), $"offline-alerts-{Guid.NewGuid():N}.db");
    private int _probes;

    [Fact]
    public async Task DeviceThatStopsReporting_GetsOneAlertUntilItHasReportedAgain()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "meter");
        await ReportAsync(client, "meter");
        _clock.Now += JustTooQuiet;

        var alert = (await WaitForAlertsAsync(client, "meter", 1)).Single();
        var stillQuiet = await ReadAfterAnotherCheckAsync(client);
        await AcknowledgeAsync(client, alert);
        var acknowledgedAndStillQuiet = await ReadAfterAnotherCheckAsync(client);
        await ReportAsync(client, "meter");
        _clock.Now += JustTooQuiet;

        alert.GetProperty("type").GetString().Should().Be("DeviceOffline");
        alert.GetProperty("severity").GetString().Should().Be("Warning");
        alert.GetProperty("deviceName").GetString().Should().Be("Device meter");
        alert.GetProperty("message").GetString().Should().StartWith("Device meter has not reported since ").And.EndWith(" UTC.");
        alert.GetProperty("isAcknowledged").GetBoolean().Should().BeFalse();
        alert.GetProperty("createdAt").GetDateTime().Kind.Should().Be(DateTimeKind.Utc);
        stillQuiet.Should().ContainSingle();
        acknowledgedAndStillQuiet.Should().ContainSingle();
        await WaitForAlertsAsync(client, "meter", 2);
    }

    [Fact]
    public async Task DeviceThatComesAndGoes_GetsOneUnacknowledgedAlertADay()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "flapping");
        var alerts = new List<JsonElement>();

        for (var outage = 0; outage < 5; outage++)
        {
            await ReportAsync(client, "flapping");
            _clock.Now += JustTooQuiet;
            alerts = await ReadAfterAnotherCheckAsync(client);
        }

        alerts.Should().ContainSingle("the first one still waits for someone to see it");

        // The outage that did not get its own alert is not forgotten.
        _clock.Now += TimeSpan.FromDays(1);
        await WaitForAlertsAsync(client, "flapping", 2);
    }

    [Fact]
    public async Task NewAndDeletedDevices_GetNoAlert()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "never-reported");
        await RegisterAsync(client, "deleted");
        await ReportAsync(client, "deleted");
        (await client.DeleteAsync("/api/v1/SmartDevices/deleted")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        _clock.Now += JustTooQuiet;

        (await ReadAfterAnotherCheckAsync(client)).Should().BeEmpty();
    }

    [Fact]
    public async Task Restart_KeepsAlertsAndGivesDevicesTimeToReport()
    {
        using (var host = StartHost())
        using (var client = await SignInAsync(host))
        {
            foreach (var device in new[] { "alerted", "returns", "stays-quiet" })
            {
                await RegisterAsync(client, device);
            }

            await ReportAsync(client, "alerted");
            _clock.Now += JustTooQuiet;
            await AcknowledgeAsync(client, (await WaitForAlertsAsync(client, "alerted", 1)).Single());
            await ReportAsync(client, "returns");
            await ReportAsync(client, "stays-quiet");
        }

        _clock.Now += TimeSpan.FromHours(1);
        using var restarted = StartHost();
        using var newClient = await SignInAsync(restarted);
        _clock.Now += TimeSpan.FromMinutes(4);
        await ReportAsync(newClient, "returns");
        _clock.Now += TimeSpan.FromSeconds(61);

        await WaitForAlertsAsync(newClient, "stays-quiet", 1);
        var alerts = await ListAsync(newClient);
        alerts.Select(DeviceId).Should().Equal("stays-quiet", "alerted");
        alerts[1].GetProperty("isAcknowledged").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task DeviceQuietForMoreThanADayBeforeTheStart_GetsNoAlert()
    {
        using (var host = StartHost())
        using (var client = await SignInAsync(host))
        {
            await RegisterAsync(client, "unplugged-long-ago");
            await ReportAsync(client, "unplugged-long-ago");
        }

        _clock.Now += TimeSpan.FromHours(25);
        using var restarted = StartHost();
        using var newClient = await SignInAsync(restarted);
        _clock.Now += JustTooQuiet;

        (await ReadAfterAnotherCheckAsync(newClient)).Should().BeEmpty();
        (await newClient.GetFromJsonAsync<JsonElement>("/api/Device")).EnumerateArray().Select(DeviceId)
            .Should().Contain("unplugged-long-ago", "the restarted API reads the same database");
    }

    [Fact]
    public async Task List_IsNewestFirstInPagesWithAFilter()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        foreach (var device in new[] { "first", "second", "third" })
        {
            await RegisterAsync(client, device);
            await ReportAsync(client, device);
            _clock.Now += JustTooQuiet;
            await WaitForAlertsAsync(client, device, 1);
        }

        var pageOne = await GetAlertsAsync(client, "?pageSize=2");
        var pageTwo = await GetAlertsAsync(client, "?pageSize=2&pageNumber=2");
        await AcknowledgeAsync(client, pageOne.GetProperty("items")[1]);

        pageOne.GetProperty("items").EnumerateArray().Select(DeviceId).Should().Equal("third", "second");
        pageOne.GetProperty("totalCount").GetInt32().Should().Be(3);
        pageOne.GetProperty("pageNumber").GetInt32().Should().Be(1);
        pageOne.GetProperty("pageSize").GetInt32().Should().Be(2);
        pageTwo.GetProperty("items").EnumerateArray().Select(DeviceId).Should().Equal("first");
        (await ListAsync(client, "?acknowledged=false")).Select(DeviceId).Should().Equal("third", "first");
        (await ListAsync(client, "?acknowledged=true")).Select(DeviceId).Should().Equal("second");
    }

    [Theory]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("pageNumber=0")]
    [InlineData("pageNumber=2147483647")]
    [InlineData("acknowledged=maybe")]
    public async Task List_RefusesValuesOutOfRange(string query)
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);

        (await client.GetAsync($"/api/v1/Alerts?{query}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AcknowledgingTwice_KeepsTheFirstTime()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "meter");
        await ReportAsync(client, "meter");
        _clock.Now += JustTooQuiet;
        var alert = (await WaitForAlertsAsync(client, "meter", 1)).Single();

        var first = await AcknowledgeAsync(client, alert);
        _clock.Now += TimeSpan.FromMinutes(1);
        var second = await AcknowledgeAsync(client, alert);

        first.GetProperty("isAcknowledged").GetBoolean().Should().BeTrue();
        second.GetProperty("acknowledgedAt").GetDateTime().Should().Be(first.GetProperty("acknowledgedAt").GetDateTime());
        second.GetProperty("createdAt").GetDateTime().Should().Be(alert.GetProperty("createdAt").GetDateTime());
        var unknown = await client.PostAsync("/api/v1/Alerts/999/acknowledge", content: null);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task SignedInClients_ReceiveASavedAlertWithinTwoSeconds()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "meter");
        await ReportAsync(client, "meter");
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(host.Server.BaseAddress, "/hubs/notifications"), options =>
            {
                // The in-memory server has no WebSockets.
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult(client.DefaultRequestHeaders.Authorization!.Parameter);
            })
            .Build();
        hub.On<JsonElement>("ReceiveDeviceAlert", alert => received.TrySetResult(alert));
        await hub.StartAsync();

        _clock.Now += JustTooQuiet;

        // The test clock makes a check start every few milliseconds, so this measures delivery.
        var finished = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        finished.Should().Be(received.Task, "an alert must reach the client within two seconds");
        var saved = (await ListAsync(client)).Single();
        (await received.Task).GetRawText().Should().Be(saved.GetRawText());

        using var anonymous = host.CreateClient();
        (await anonymous.PostAsync("/hubs/notifications/negotiate?negotiateVersion=1", content: null))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private WebApplicationFactory<Program> StartHost() =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("InitialAdmin:Password", _adminPassword);
            // Nothing listens on this port, so the tests never reach a real broker.
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", "1");
            builder.UseSetting("DeviceConfiguration:MaxOfflineTimeMinutes", "5");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.RemoveAll<DbContextOptions<SmartHomeDbContext>>();
                services.AddDbContext<SmartHomeDbContext>(options => options.UseSqlite($"Data Source={_databaseFile}"));
                // Simulated readings count as reports and use the real clock.
                foreach (var worker in services.Where(s => s.ImplementationType == typeof(DeviceDataCollectionService)).ToList())
                {
                    services.Remove(worker);
                }
            });
        });

    private async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/Auth/login",
            new { username = "admin", password = _adminPassword });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    private static async Task RegisterAsync(HttpClient client, string deviceId)
    {
        var response = await client.PostAsJsonAsync("/api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = deviceId,
            deviceFriendlyName = $"Device {deviceId}",
            manufacturerName = "Acme",
            deviceType = (int)DeviceCategory.EnergyMeter
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static async Task ReportAsync(HttpClient client, string deviceId)
    {
        var response = await client.PostAsJsonAsync("/api/Device/telemetry", new { deviceId, powerConsumption = 40 });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    private static async Task<JsonElement> GetAlertsAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync($"/api/v1/Alerts{query}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<List<JsonElement>> ListAsync(HttpClient client, string query = "") =>
        (await GetAlertsAsync(client, query)).GetProperty("items").EnumerateArray().ToList();

    private static async Task<JsonElement> AcknowledgeAsync(HttpClient client, JsonElement alert)
    {
        var response = await client.PostAsync($"/api/v1/Alerts/{alert.GetProperty("id").GetInt32()}/acknowledge", content: null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string? DeviceId(JsonElement item) => item.GetProperty("deviceId").GetString();

    private static async Task<List<JsonElement>> WaitForAlertsAsync(HttpClient client, string deviceId, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        List<JsonElement> alerts;
        do
        {
            alerts = (await ListAsync(client)).Where(alert => DeviceId(alert) == deviceId).ToList();
        }
        while (alerts.Count < count && DateTime.UtcNow < deadline);

        alerts.Should().HaveCount(count, "device {0} went quiet that many times", deviceId);
        return alerts;
    }

    /// <summary>
    /// Lists the alerts once a check has certainly run. A check goes through devices in the
    /// order they were registered, so the alert of a newly registered probe comes last.
    /// Moves the clock by <see cref="JustTooQuiet"/>.
    /// </summary>
    private async Task<List<JsonElement>> ReadAfterAnotherCheckAsync(HttpClient client)
    {
        var probe = $"probe-{++_probes}";
        await RegisterAsync(client, probe);
        await ReportAsync(client, probe);
        _clock.Now += JustTooQuiet;
        await WaitForAlertsAsync(client, probe, 1);
        return (await ListAsync(client)).Where(alert => !DeviceId(alert)!.StartsWith("probe-")).ToList();
    }

    public void Dispose()
    {
        _factory.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            File.Delete(_databaseFile + suffix);
        }
    }

    /// <summary>The tests set the time. Waiting on this clock always takes 20 ms.</summary>
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(20), period);
    }
}

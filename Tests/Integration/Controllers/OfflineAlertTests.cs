using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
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
    private readonly QueryHook _deviceQuery = new();

    [Fact]
    public async Task DeviceThatStopsReporting_GetsOneAlertUntilItHasReportedAgain()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "meter");
        await ReportAsync(client, "meter");
        await PassAsync(JustTooQuiet);

        var alert = (await ListAsync(client)).Single();
        await PassAsync(JustTooQuiet);
        var stillQuiet = await ListAsync(client);
        await AcknowledgeAsync(client, alert);
        await PassAsync(JustTooQuiet);
        var acknowledgedAndStillQuiet = await ListAsync(client);
        await ReportAsync(client, "meter");
        await PassAsync(JustTooQuiet);

        alert.GetProperty("type").GetString().Should().Be("DeviceOffline");
        alert.GetProperty("severity").GetString().Should().Be("Warning");
        alert.GetProperty("deviceName").GetString().Should().Be("Device meter");
        alert.GetProperty("message").GetString().Should().StartWith("Device meter has not reported since ").And.EndWith(" UTC.");
        alert.GetProperty("isAcknowledged").GetBoolean().Should().BeFalse();
        alert.GetProperty("createdAt").GetDateTime().Kind.Should().Be(DateTimeKind.Utc);
        stillQuiet.Should().ContainSingle();
        acknowledgedAndStillQuiet.Should().ContainSingle();
        (await ListAsync(client)).Should().HaveCount(2);
    }

    [Fact]
    public async Task DeviceThatComesAndGoes_GetsOneUnacknowledgedAlertADay()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "flapping");

        for (var outage = 0; outage < 5; outage++)
        {
            await ReportAsync(client, "flapping");
            await PassAsync(JustTooQuiet);
        }

        (await ListAsync(client)).Should().ContainSingle("the first one still waits for someone to see it");

        // The outage that did not get its own alert is not forgotten.
        await _clock.CheckAfterAsync(TimeSpan.FromDays(1));
        await PassAsync(JustTooQuiet);
        (await ListAsync(client)).Should().HaveCount(2);
    }

    [Fact]
    public async Task NewAndDeletedDevices_GetNoAlert()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "never-reported");
        await RegisterAsync(client, "deleted");
        await ReportAsync(client, "deleted");
        (await client.DeleteAsync("/api/v1/SmartDevices/deleted?forceDelete=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await PassAsync(JustTooQuiet);

        (await ListAsync(client)).Should().BeEmpty();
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
            await PassAsync(JustTooQuiet);
            await AcknowledgeAsync(client, (await ListAsync(client)).Single());
            await ReportAsync(client, "returns");
            await ReportAsync(client, "stays-quiet");
        }

        _clock.Now += TimeSpan.FromHours(1);
        using var restarted = StartHost();
        using var newClient = await SignInAsync(restarted);
        await PassAsync(TimeSpan.FromMinutes(4));
        await ReportAsync(newClient, "returns");
        await PassAsync(TimeSpan.FromSeconds(61));

        var alerts = await ListAsync(newClient);
        alerts.Select(DeviceId).Should().Equal("stays-quiet", "alerted");
        alerts[1].GetProperty("isAcknowledged").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Start_AlertsForDevicesHeardOnTheLastDayTheApiRan()
    {
        foreach (var device in new[] { "unplugged-long-ago", "died-while-the-api-was-off" })
        {
            using var earlier = StartHost();
            using var earlierClient = await SignInAsync(earlier);
            await RegisterAsync(earlierClient, device);
            await ReportAsync(earlierClient, device);
            _clock.Now += TimeSpan.FromHours(25);
        }

        using var host = StartHost();
        using var client = await SignInAsync(host);
        await PassAsync(JustTooQuiet);

        (await ListAsync(client)).Select(DeviceId).Should().Equal("died-while-the-api-was-off");
    }

    [Fact]
    public async Task HostThatSlept_GivesDevicesTimeToReportAgain()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        foreach (var device in new[] { "returns", "stays-quiet" })
        {
            await RegisterAsync(client, device);
            await ReportAsync(client, device);
        }

        await _clock.CheckAfterAsync(TimeSpan.FromHours(1));
        var afterWaking = await ListAsync(client);
        await PassAsync(TimeSpan.FromMinutes(4));
        await ReportAsync(client, "returns");
        await PassAsync(TimeSpan.FromSeconds(61));

        afterWaking.Should().BeEmpty("no device could report while the host slept");
        (await ListAsync(client)).Select(DeviceId).Should().Equal("stays-quiet");
    }

    [Fact]
    public async Task DatabaseThatWasAway_GivesDevicesTimeToReportAgain()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "meter");
        await ReportAsync(client, "meter");

        _deviceQuery.Then = () => throw new SqliteException("unable to open database file", 14);
        await PassAsync(TimeSpan.FromMinutes(10));
        _deviceQuery.Then = null;
        await PassAsync(TimeSpan.FromSeconds(30));
        var afterReturning = await ListAsync(client);
        await PassAsync(JustTooQuiet);

        afterReturning.Should().BeEmpty("no report could be saved while the database was away");
        (await ListAsync(client)).Should().ContainSingle();
    }

    [Fact]
    public async Task CancelledQuery_DoesNotStopTheChecks()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "meter");
        await ReportAsync(client, "meter");
        await PassAsync(JustTooQuiet - TimeSpan.FromSeconds(1));

        _deviceQuery.Then = () => throw new TaskCanceledException("The database driver gave up.");
        await PassAsync(TimeSpan.FromSeconds(1));
        _deviceQuery.Then = null;
        await PassAsync(TimeSpan.FromSeconds(30));

        (await ListAsync(client)).Should().ContainSingle("one failed check only delays the alert");
    }

    [Fact]
    public async Task ReportDuringTheCheck_StartsANewOutage()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "meter");
        await ReportAsync(client, "meter");
        await PassAsync(JustTooQuiet - TimeSpan.FromSeconds(1));

        _deviceQuery.Then = async () =>
        {
            _deviceQuery.Then = null;
            _clock.Now += TimeSpan.FromSeconds(1);
            await ReportAsync(client, "meter");
            _clock.Now += TimeSpan.FromSeconds(1);
        };
        await PassAsync(TimeSpan.FromSeconds(1));
        await AcknowledgeAsync(client, (await ListAsync(client)).Single());
        await PassAsync(JustTooQuiet);

        (await ListAsync(client)).Should().HaveCount(2, "the device reported after the first alert's check began");
    }

    [Fact]
    public async Task FailedHubSend_KeepsTheAlertAndTheOnesAfterIt()
    {
        var hub = new Mock<IHubContext<SystemNotificationHub>>();
        hub.Setup(h => h.Clients.All.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The backplane gave up."));
        using var host = StartHost(services => services.AddSingleton(hub.Object));
        using var client = await SignInAsync(host);
        foreach (var device in new[] { "first", "second" })
        {
            await RegisterAsync(client, device);
            await ReportAsync(client, device);
        }

        await PassAsync(JustTooQuiet);

        (await ListAsync(client)).Select(DeviceId).Should().BeEquivalentTo("first", "second");
        hub.VerifyAll();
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
            await PassAsync(JustTooQuiet);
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
        await PassAsync(JustTooQuiet);
        var alert = (await ListAsync(client)).Single();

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

        await PassAsync(JustTooQuiet);

        var finished = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        finished.Should().Be(received.Task, "an alert must reach the client within two seconds");
        var saved = (await ListAsync(client)).Single();
        (await received.Task).GetRawText().Should().Be(saved.GetRawText());

        using var anonymous = host.CreateClient();
        (await anonymous.PostAsync("/hubs/notifications/negotiate?negotiateVersion=1", content: null))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private WebApplicationFactory<Program> StartHost(Action<IServiceCollection>? configure = null) =>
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
                // EF Core 9 and later register more than DbContextOptions for a context.
                foreach (var options in services
                    .Where(s => s.ServiceType.GenericTypeArguments.Contains(typeof(SmartHomeDbContext))).ToList())
                {
                    services.Remove(options);
                }
                services.AddDbContext<SmartHomeDbContext>(options =>
                    options.UseSqlite($"Data Source={_databaseFile}").AddInterceptors(_deviceQuery));
                configure?.Invoke(services);
            });
        });

    private async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        await _clock.CheckDoneAsync();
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

    /// <summary>Lets time pass as it does in a running API, with a check every 30 seconds.</summary>
    private async Task PassAsync(TimeSpan time)
    {
        for (var step = TimeSpan.FromSeconds(30); time > TimeSpan.Zero; time -= step)
        {
            await _clock.CheckAfterAsync(time < step ? time : step);
        }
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

    /// <summary>The tests set the time and start each check of the worker, the only one that waits 30 seconds on this clock.</summary>
    private sealed class TestClock : TimeProvider
    {
        private readonly SemaphoreSlim _checkDone = new(0);
        private ITimer? _untilNextCheck;

        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromSeconds(30))
            {
                return base.CreateTimer(callback, state, dueTime, period);
            }

            _untilNextCheck = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            _checkDone.Release();
            return _untilNextCheck;
        }

        public async Task CheckDoneAsync() =>
            (await _checkDone.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the worker must finish its check and wait for the next one");

        public Task CheckAfterAsync(TimeSpan time)
        {
            Now += time;
            _untilNextCheck!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            return CheckDoneAsync();
        }
    }

    /// <summary>Runs an action right after the worker has read the devices that went quiet.</summary>
    private sealed class QueryHook : DbCommandInterceptor
    {
        public Func<Task>? Then { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Then != null && command.CommandText.Contains("\"SmartDevices\"") && command.CommandText.Contains("\"DeviceAlerts\""))
            {
                await Then();
            }

            return result;
        }
    }
}

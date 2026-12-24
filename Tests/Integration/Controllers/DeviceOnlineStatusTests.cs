using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// A device is online while its last report is at most
/// <c>DeviceConfiguration:MaxOfflineTimeMinutes</c> old.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "DeviceController")]
public sealed class DeviceOnlineStatusTests : IDisposable
{
    private const string TimeoutSetting = "DeviceConfiguration:MaxOfflineTimeMinutes";
    private const string DeviceId = "status-meter-01";
    private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
    private readonly ManualClock _clock = new();
    private readonly SmartDeviceWebApplicationFactory _factory = new();

    [Theory]
    [InlineData("5", 299, true)]
    [InlineData("5", 300, true)]
    [InlineData("5", 301, false)]
    [InlineData("10", 301, true)]
    [InlineData("10", 601, false)]
    public async Task Status_ExpiresAfterTheConfiguredTimeout(string timeoutMinutes, int secondsSinceReport, bool expected)
    {
        using var host = StartHost(timeoutMinutes);
        using var client = await SignInAsync(host);
        await RegisterAsync(client, DeviceId);
        await ReportAsync(client, DeviceId);

        _clock.Now += TimeSpan.FromSeconds(secondsSinceReport);

        (await ReadStatusEverywhereAsync(client)).Should().OnlyContain(status => status.Value == expected);
    }

    [Fact]
    public async Task FreshReport_BringsAnExpiredDeviceBackOnline()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, DeviceId);
        await ReportAsync(client, DeviceId);
        _clock.Now += TimeSpan.FromHours(2);
        var expired = await ReadStatusEverywhereAsync(client);

        await ReportAsync(client, DeviceId);

        expired.Should().OnlyContain(status => !status.Value);
        (await ReadStatusEverywhereAsync(client)).Should().OnlyContain(status => status.Value);
    }

    [Fact]
    public async Task RegisteredDeviceThatNeverReported_IsOffline()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);

        // The caller cannot declare a device online either.
        await RegisterAsync(client, DeviceId, isCurrentlyOnline: true);

        (await ReadStatusEverywhereAsync(client)).Should().OnlyContain(status => !status.Value);
    }

    [Fact]
    public async Task LastReport_IsMissingUntilThereIsOneAndStaysAfterTheDeviceGoesOffline()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, DeviceId);
        var beforeTheFirst = await ReadLastReportEverywhereAsync(client);

        await ReportAsync(client, DeviceId);
        var reportedAt = _clock.Now.UtcDateTime;
        var online = await ReadLastReportEverywhereAsync(client);
        _clock.Now += TimeSpan.FromHours(2);
        await ToggleAsync(client);
        var offline = await ReadLastReportEverywhereAsync(client);

        beforeTheFirst.Should().HaveCount(4).And.OnlyContain(time => time.Value == null);
        online.Should().OnlyContain(time => time.Value == reportedAt);
        offline.Should().OnlyContain(time => time.Value == reportedAt);
    }

    [Fact]
    public async Task PausingADevice_ChangesNeitherAnOnlineNorAnExpiredStatus()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, DeviceId);
        await ReportAsync(client, DeviceId);

        await ToggleAsync(client);
        var whileReporting = await ReadDeviceAsync(client);
        _clock.Now += TimeSpan.FromHours(2);
        await ToggleAsync(client);
        var afterExpiry = await ReadDeviceAsync(client);

        whileReporting.GetProperty("isActive").GetBoolean().Should().BeFalse();
        whileReporting.GetProperty("isOnline").GetBoolean().Should().BeTrue();
        afterExpiry.GetProperty("isOnline").GetBoolean().Should().BeFalse("a request from a user is not a report from the device");
    }

    [Theory]
    [InlineData(300, true)]
    [InlineData(301, false)]
    public async Task TimestampInTheFuture_CountsOnlyWithinTheTimeout(int secondsAhead, bool expected)
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, DeviceId);
        await ReportAsync(client, DeviceId);
        using (var scope = host.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
            (await context.SmartDevices.SingleAsync()).LastCommunicationTime =
                _clock.Now.UtcDateTime.AddSeconds(secondsAhead);
            await context.SaveChangesAsync();
        }

        (await ReadStatusEverywhereAsync(client)).Should().OnlyContain(status => status.Value == expected);
    }

    [Fact]
    public async Task CurrentPowerTotal_LeavesOutExpiredDevices()
    {
        using var host = StartHost();
        using var client = await SignInAsync(host);
        await RegisterAsync(client, "unplugged-heater");
        await RegisterAsync(client, DeviceId);
        await ReportAsync(client, "unplugged-heater", watts: 2000);
        _clock.Now += TimeSpan.FromMinutes(6);
        await ReportAsync(client, DeviceId, watts: 40);

        using var scope = host.Services.CreateScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<IEnergyConsumptionAnalyzer>()
            .GetRealTimeEnergyConsumptionAsync();

        snapshot.TotalCurrentPowerWatts.Should().Be(40);
        snapshot.DeviceConsumptionBreakdown.Select(device => device.DeviceIdentifier).Should().Equal(DeviceId);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void InvalidTimeout_StopsStartupAndNamesTheSetting(string timeoutMinutes)
    {
        using var host = StartHost(timeoutMinutes);

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage($"*{TimeoutSetting}*");
    }

    [Fact]
    public async Task DemoDevices_ShowAsOnlineInDevelopment()
    {
        // They are seeded with an old timestamp, so this depends on the worker that simulates their reports.
        using var host = StartHost(environment: "Development");
        using var client = await SignInAsync(host);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        List<bool> online;

        do
        {
            await Task.Delay(100);
            var devices = await client.GetFromJsonAsync<JsonElement>("/api/Device");
            online = devices.EnumerateArray().Select(device => device.GetProperty("isOnline").GetBoolean()).ToList();
        }
        while (online.Contains(false) && DateTime.UtcNow < deadline);

        online.Should().HaveCount(5).And.OnlyContain(isOnline => isOnline);
    }

    private WebApplicationFactory<Program> StartHost(string timeoutMinutes = "5", string environment = "Production") =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("InitialAdmin:Password", _adminPassword);
            builder.UseSetting(TimeoutSetting, timeoutMinutes);
            builder.ConfigureServices(services => services
                .AddSingleton<TimeProvider>(_clock)
                // Takes every message, so the tests never reach a real broker.
                .AddSingleton(Mock.Of<IMqttClientService>()));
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

    private static async Task RegisterAsync(HttpClient client, string deviceId, bool isCurrentlyOnline = false)
    {
        var response = await client.PostAsJsonAsync("/api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = deviceId,
            deviceFriendlyName = "Hallway meter",
            manufacturerName = "Acme",
            deviceType = (int)DeviceCategory.EnergyMeter,
            isCurrentlyOnline
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static async Task ReportAsync(HttpClient client, string deviceId, int watts = 40)
    {
        var response = await client.PostAsJsonAsync("/api/Device/telemetry", new { deviceId, powerConsumption = watts });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    private static async Task ToggleAsync(HttpClient client) =>
        (await client.PostAsync($"/api/Device/{DeviceId}/toggle", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);

    private static Task<JsonElement> ReadDeviceAsync(HttpClient client) =>
        client.GetFromJsonAsync<JsonElement>($"/api/Device/{DeviceId}");

    /// <summary>Reads the status of the only device from both API families.</summary>
    private static async Task<Dictionary<string, bool>> ReadStatusEverywhereAsync(HttpClient client)
    {
        var list = await client.GetFromJsonAsync<JsonElement>("/api/Device");
        var smartList = await client.GetFromJsonAsync<JsonElement>("/api/v1/SmartDevices");
        var smartDetail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/SmartDevices/{DeviceId}");
        return new Dictionary<string, bool>
        {
            ["GET /api/Device"] = list[0].GetProperty("isOnline").GetBoolean(),
            ["GET /api/Device/{id}"] = (await ReadDeviceAsync(client)).GetProperty("isOnline").GetBoolean(),
            ["GET /api/v1/SmartDevices"] = smartList.GetProperty("items")[0].GetProperty("isCurrentlyOnline").GetBoolean(),
            ["GET /api/v1/SmartDevices/{id}"] = smartDetail.GetProperty("isCurrentlyOnline").GetBoolean()
        };
    }

    /// <summary>The answers leave out a value that is missing.</summary>
    private static async Task<Dictionary<string, DateTime?>> ReadLastReportEverywhereAsync(HttpClient client)
    {
        var list = await client.GetFromJsonAsync<JsonElement>("/api/Device");
        var smartList = await client.GetFromJsonAsync<JsonElement>("/api/v1/SmartDevices");
        var smartDetail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/SmartDevices/{DeviceId}");
        return new Dictionary<string, DateTime?>
        {
            ["GET /api/Device"] = Time(list[0], "lastSeen"),
            ["GET /api/Device/{id}"] = Time(await ReadDeviceAsync(client), "lastSeen"),
            ["GET /api/v1/SmartDevices"] = Time(smartList.GetProperty("items")[0], "lastCommunicationTime"),
            ["GET /api/v1/SmartDevices/{id}"] = Time(smartDetail, "lastCommunicationTime")
        };

        static DateTime? Time(JsonElement device, string name) =>
            device.TryGetProperty(name, out var time) && time.ValueKind != JsonValueKind.Null ? time.GetDateTime().ToUniversalTime() : null;
    }

    public void Dispose() => _factory.Dispose();

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}

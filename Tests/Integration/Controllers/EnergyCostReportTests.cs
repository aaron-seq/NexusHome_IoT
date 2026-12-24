using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using NexusHome.IoT.Core.Domain;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

[Trait("Category", "Integration")]
[Trait("Component", "EnergyController")]
public sealed class EnergyCostReportTests : IDisposable
{
    private const string DeviceId = "cost-report-lamp-01";
    private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
    private readonly SmartDeviceWebApplicationFactory _factory = new();

    [Theory]
    [InlineData(new[] { 0 }, 0.0)]
    [InlineData(new[] { 0, 500 }, 0.06)]
    public async Task CostReport_AddsUpReadingsIncludingZeros(int[] watts, double expectedCost)
    {
        using var host = _factory.WithWebHostBuilder(builder =>
        {
            // Production has no demo devices, so only the readings below have a cost.
            builder.UseEnvironment("Production");
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("InitialAdmin:Password", _adminPassword);
            // Nothing listens on this port, so the tests never reach a real broker.
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", "1");
        });
        using var client = await SignInAsync(host);
        var registered = await client.PostAsJsonAsync("/api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = DeviceId,
            deviceFriendlyName = "Hallway lamp",
            manufacturerName = "Acme",
            deviceType = (int)DeviceCategory.Lighting
        });
        registered.StatusCode.Should().Be(HttpStatusCode.Created);

        var start = DateTime.UtcNow.Date.AddDays(-1);
        foreach (var averageWatts in watts)
        {
            // One hour each, because power without a period says nothing about energy.
            var sent = await client.PostAsJsonAsync("/api/Device/telemetry",
                new { deviceId = DeviceId, interval = new { start, end = start.AddHours(1), averageWatts } });
            start = start.AddHours(1);
            sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        var response = await client.GetAsync("/api/Energy/cost");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        report.GetProperty("totalCost").GetDecimal().Should().Be((decimal)expectedCost);
        report.GetProperty("averageCostPerKwh").GetDecimal().Should().Be(0.12m);
    }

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

    public void Dispose() => _factory.Dispose();
}

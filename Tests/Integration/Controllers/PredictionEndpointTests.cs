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

/// <summary>Calls the endpoint with the services that Program.cs registers, not mocks.</summary>
[Trait("Category", "Integration")]
[Trait("Component", "PredictionController")]
public sealed class PredictionEndpointTests : IDisposable
{
    private const string DeviceId = "prediction-lamp-01";
    private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
    private readonly SmartDeviceWebApplicationFactory _factory = new();

    [Fact]
    public async Task NextAction_ReturnsAHeuristicSuggestionForAKnownDevice()
    {
        using var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("InitialAdmin:Password", _adminPassword);
            // Nothing listens on this port, so the test never reaches a real broker.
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

        // The probability is random, so repeat the call and check what holds for every value.
        for (var i = 0; i < 20; i++)
        {
            var suggestion = await client.GetFromJsonAsync<JsonElement>($"/api/Prediction/next-action/{DeviceId}");

            suggestion.GetProperty("method").GetString().Should().Be("heuristic");
            suggestion.GetProperty("deviceId").GetString().Should().Be(DeviceId);
            var confidence = suggestion.GetProperty("confidence").GetInt32();
            switch (suggestion.GetProperty("actionCommand").GetString())
            {
                case "ScheduleMaintenance": confidence.Should().BeInRange(70, 100); break;
                case "TurnOn": confidence.Should().Be(85); break;
                case "EnablePowerSave": confidence.Should().Be(60); break;
                case var other: other.Should().BeNull("only the three commands above exist"); break;
            }
        }

        var unknown = await client.GetAsync("/api/Prediction/next-action/no-such-device");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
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

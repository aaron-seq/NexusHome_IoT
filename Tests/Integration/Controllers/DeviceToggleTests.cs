using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Switching a device off is not deleting it, through either API family.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "DeviceController")]
public sealed class DeviceToggleTests : IDisposable
{
    private const string OldRoute = "/api/Device";
    private const string V1Route = "/api/v1/SmartDevices";
    private const string DeviceId = "toggle-lamp-01";
    private readonly SignedInDevicesApiFactory _factory = new();
    private readonly HttpClient _client;

    public DeviceToggleTests() => _client = _factory.CreateSignedInClient();

    [Theory]
    [InlineData(OldRoute, HttpStatusCode.OK)]
    [InlineData(V1Route, HttpStatusCode.Accepted)]
    public async Task Toggle_SendsTheWantedStateAndKeepsTheDeviceInEveryList(string route, HttpStatusCode success)
    {
        await RegisterAsync();
        var stateOfANewDevice = await ReadIsOnAsync();

        var on = await ToggleAsync(route);
        var stateAfterOn = await ReadIsOnAsync();
        var off = await ToggleAsync(route);

        on.StatusCode.Should().Be(success);
        off.StatusCode.Should().Be(success);
        stateOfANewDevice.Should().BeFalse("nothing has switched it on yet, whatever the request said");
        stateAfterOn.Should().BeTrue();
        (await ReadIsOnAsync()).Should().BeFalse();
        (await ListsWithTheDeviceAsync()).Should().Equal(OldRoute, V1Route);
        SentCommands().Should().Equal("on", "off");
    }

    [Theory]
    [InlineData(OldRoute)]
    [InlineData(V1Route)]
    public async Task Toggle_WithAWantedState_GivesThatStateHoweverOftenItIsSent(string route)
    {
        await RegisterAsync();
        var states = new List<bool>();

        foreach (var on in new[] { "false", "false", "true", "true" })
        {
            var response = await _client.PostAsync($"{route}/{DeviceId}/toggle?on={on}", content: null);
            response.IsSuccessStatusCode.Should().BeTrue();
            states.Add(await ReadIsOnAsync());
        }

        states.Should().Equal(false, false, true, true);
        SentCommands().Should().Equal("off", "off", "on", "on");
        (await _client.PostAsync($"{route}/{DeviceId}/toggle?on=maybe", content: null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(OldRoute)]
    [InlineData(V1Route)]
    public async Task Toggle_WhenTheCommandCannotBeSent_FailsAndChangesNothing(string route)
    {
        await RegisterAsync();
        _factory.Broker
            .Setup(broker => broker.PublishAsync($"nexushome/devices/{DeviceId}/cmd",
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Not connected"));
        var before = await ReadStoredDeviceAsync();

        var response = await ToggleAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain(route == V1Route ? "MQTT broker" : "no working connection to your devices");
        (await ReadStoredDeviceAsync()).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData(OldRoute)]
    [InlineData(V1Route)]
    public async Task Toggle_WhenTheDeviceIsDeletedMeanwhile_ReturnsConflict(string route)
    {
        await RegisterAsync();
        _factory.Broker
            .Setup(broker => broker.PublishAsync($"nexushome/devices/{DeviceId}/cmd",
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(() => _client.DeleteAsync($"{V1Route}/{DeviceId}"));

        var response = await ToggleAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadStoredDeviceAsync()).IsActive.Should().BeFalse();
    }

    // Earlier versions took any identifier, and their toggle deleted the device.
    [Theory]
    [InlineData("kitchen lamp")]
    [InlineData("l1")]
    public async Task Register_OldIdentifierOfADeletedDevice_BringsItBackWithTheConfigurationThatIsNotSent(string identifier)
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
            context.SmartDevices.Add(new SmartHomeDevice
            {
                UniqueDeviceIdentifier = identifier,
                DeviceFriendlyName = "Old name",
                ManufacturerName = "Acme",
                DeviceConfigurationJson = "old configuration",
                AdditionalMetadataJson = "old metadata",
                IsActive = false
            });
            await context.SaveChangesAsync();
        }

        var response = await _client.PostAsJsonAsync(V1Route, new
        {
            uniqueDeviceIdentifier = identifier,
            deviceFriendlyName = "New name",
            manufacturerName = "Acme",
            additionalMetadataJson = "new metadata"
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var device = await _client.GetFromJsonAsync<JsonElement>(response.Headers.Location);
        device.GetProperty("uniqueDeviceIdentifier").GetString().Should().Be(identifier);
        device.GetProperty("deviceFriendlyName").GetString().Should().Be("New name");
        device.GetProperty("deviceConfigurationJson").GetString().Should().Be("old configuration");
        device.GetProperty("additionalMetadataJson").GetString().Should().Be("new metadata");
    }

    [Theory]
    [InlineData(OldRoute)]
    [InlineData(V1Route)]
    public async Task DeletedDevice_IsInNoListAndCannotBeToggledBack(string route)
    {
        await RegisterAsync();
        (await _client.DeleteAsync($"{V1Route}/{DeviceId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var toggle = await ToggleAsync(route);
        var read = await _client.GetAsync($"{route}/{DeviceId}");

        toggle.StatusCode.Should().Be(HttpStatusCode.NotFound);
        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListsWithTheDeviceAsync()).Should().BeEmpty();
        SentCommands().Should().BeEmpty();
    }

    [Fact]
    public async Task DeletedDevice_CannotReportTelemetry()
    {
        await RegisterAsync();
        await _client.DeleteAsync($"{V1Route}/{DeviceId}");

        var response = await _client.PostAsJsonAsync($"{OldRoute}/telemetry", new { deviceId = DeviceId, powerConsumption = 40 });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadStoredDeviceAsync()).CurrentPowerConsumption.Should().Be(0);
    }

    private async Task RegisterAsync()
    {
        var response = await _client.PostAsJsonAsync(V1Route, new
        {
            uniqueDeviceIdentifier = DeviceId,
            deviceFriendlyName = "Hallway lamp",
            manufacturerName = "Acme",
            deviceType = (int)DeviceCategory.Lighting,
            currentStatus = (int)DeviceOperationalStatus.ActiveAndRunning
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private Task<HttpResponseMessage> ToggleAsync(string route) =>
        _client.PostAsync($"{route}/{DeviceId}/toggle", content: null);

    private async Task<bool> ReadIsOnAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>($"{OldRoute}/{DeviceId}")).GetProperty("isActive").GetBoolean();

    private async Task<List<string>> ListsWithTheDeviceAsync()
    {
        var found = new List<string>();
        foreach (var route in new[] { OldRoute, V1Route })
        {
            if ((await _client.GetStringAsync(route)).Contains(DeviceId))
            {
                found.Add(route);
            }
        }

        return found;
    }

    private async Task<SmartHomeDevice> ReadStoredDeviceAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        return await context.SmartDevices.AsNoTracking().SingleAsync();
    }

    private IEnumerable<string?> SentCommands() =>
        _factory.Broker.Invocations
            .Where(call => call.Method.Name == nameof(IMqttClientService.PublishAsync)
                && (string)call.Arguments[0]! == $"nexushome/devices/{DeviceId}/cmd")
            .Select(call => JsonSerializer.Deserialize<JsonElement>((string)call.Arguments[1]!).GetProperty("Command").GetString());

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}

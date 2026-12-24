using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Server;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Drives the real HTTP pipeline in the Production environment on an empty
/// database: bootstrap an administrator, sign in, then create and toggle a
/// device with and without an MQTT broker.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "SmartDevicesController")]
public sealed class DeviceLifecycleTests : IDisposable
{
    private const string DeviceId = "lifecycle-lamp-01";
    private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
    private readonly SmartDeviceWebApplicationFactory _factory = new();

    [Fact]
    public async Task RegisterDevice_WithoutBroker_Returns201WithResolvableLocationAndStoresItOnce()
    {
        using var host = StartHost(mqttPort: UnusedPort());
        using var client = await SignInAsync(host);

        var response = await client.PostAsJsonAsync("/api/v1/SmartDevices", NewDevice());

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var found = await client.GetFromJsonAsync<JsonElement>(response.Headers.Location);
        found.GetProperty("uniqueDeviceIdentifier").GetString().Should().Be(DeviceId);

        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        (await context.SmartDevices.CountAsync(d => d.UniqueDeviceIdentifier == DeviceId)).Should().Be(1);
    }

    [Fact]
    public async Task RegisterDevice_RecordsTheSignedInUserAsOwner()
    {
        using var host = StartHost(mqttPort: UnusedPort());
        using var client = await SignInAsync(host);

        var response = await client.PostAsJsonAsync("/api/v1/SmartDevices", new
        {
            id = 777,
            createdByUserId = "someone-else",
            uniqueDeviceIdentifier = DeviceId,
            deviceFriendlyName = "Hallway lamp",
            manufacturerName = "Acme",
            deviceType = (int)DeviceCategory.Lighting,
            associatedAutomationRules = new[] { new { name = "Linked rule" } }
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        var owner = await context.Users.SingleAsync(u => u.Username == "owner");
        var stored = await context.SmartDevices.SingleAsync();
        using var all = new AssertionScope();
        stored.Id.Should().NotBe(777);
        stored.CreatedByUserId.Should().Be(owner.Id.ToString());
        (await context.AutomationRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RegisterDevice_WithoutAManufacturer_LeavesItEmpty()
    {
        using var host = StartHost(mqttPort: UnusedPort());
        using var client = await SignInAsync(host);

        var response = await client.PostAsJsonAsync("/api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = DeviceId,
            deviceFriendlyName = "Hallway lamp",
            deviceType = (int)DeviceCategory.Lighting
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.GetFromJsonAsync<JsonElement>($"/api/Device/{DeviceId}")).GetProperty("manufacturer").GetString().Should().BeEmpty();
    }

    [Fact]
    public async Task ToggleDevice_WithoutBroker_Returns503ExplainingThatNothingWasSent()
    {
        using var host = StartHost(mqttPort: UnusedPort());
        using var client = await SignInAsync(host);
        await client.PostAsJsonAsync("/api/v1/SmartDevices", NewDevice());

        var response = await client.PostAsync($"/api/v1/SmartDevices/{DeviceId}/toggle", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("detail").GetString().Should().Contain("MQTT broker");
    }

    [Fact]
    public async Task DeviceStatusHub_AcceptsASignedInUser()
    {
        using var host = StartHost(mqttPort: UnusedPort());
        using var client = await SignInAsync(host);

        var response = await client.PostAsync("/hubs/deviceStatus/negotiate?negotiateVersion=1", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task NextAction_StatesThatItIsHeuristic()
    {
        using var host = StartHost(mqttPort: UnusedPort());
        using var client = await SignInAsync(host);
        await client.PostAsJsonAsync("/api/v1/SmartDevices", NewDevice());

        var suggestion = await client.GetFromJsonAsync<JsonElement>($"/api/Prediction/next-action/{DeviceId}");

        suggestion.GetProperty("method").GetString().Should().Be("heuristic");
    }

    [Fact]
    public async Task RegisterAndToggle_WithBroker_PublishOnlyTheCommand()
    {
        var port = UnusedPort();
        var topics = new ConcurrentQueue<string>();
        using var broker = CreateBroker(port);
        broker.InterceptingPublishAsync += args =>
        {
            topics.Enqueue(args.ApplicationMessage.Topic);
            return Task.CompletedTask;
        };
        await broker.StartAsync();

        using var host = StartHost(port);
        using var client = await SignInAsync(host);
        var mqtt = host.Services.GetRequiredService<IMqttClientService>();
        await WaitUntilAsync(() => mqtt.IsConnected, "the API to connect to the broker");

        var created = await client.PostAsJsonAsync("/api/v1/SmartDevices", NewDevice());
        var toggled = await client.PostAsync($"/api/v1/SmartDevices/{DeviceId}/toggle", content: null);

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        toggled.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await WaitUntilAsync(() => topics.Count >= 1, "the command to reach the broker");
        topics.Should().Equal($"nexushome/devices/{DeviceId}/cmd");
    }

    [Fact]
    public async Task RegisterAndToggle_WhenTheBrokerStopsAnswering_StoreTheDeviceButNotTheSwitch()
    {
        var port = UnusedPort();
        var answering = new TaskCompletionSource();
        using var broker = CreateBroker(port);
        broker.InterceptingPublishAsync += _ => answering.Task;
        await broker.StartAsync();

        using var host = StartHost(port);
        using var client = await SignInAsync(host);
        var mqtt = host.Services.GetRequiredService<IMqttClientService>();
        await WaitUntilAsync(() => mqtt.IsConnected, "the API to connect to the broker");

        var created = await client.PostAsJsonAsync("/api/v1/SmartDevices", NewDevice());
        var toggled = await client.PostAsync($"/api/v1/SmartDevices/{DeviceId}/toggle", content: null);
        var stillConnected = mqtt.IsConnected;
        answering.SetResult();

        using var scope = host.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>().SmartDevices.SingleAsync();
        using var all = new AssertionScope();
        stillConnected.Should().BeTrue("a broker that lost power looks connected until the keep-alive fails");
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        toggled.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        stored.IsSwitchedOn.Should().BeFalse();
    }

    [Theory]
    [InlineData("lamp+1")]
    [InlineData("lamp#1")]
    public async Task Register_WithMqttWildcardInIdentifier_IsRejected(string identifier)
    {
        using var host = StartHost(mqttPort: UnusedPort());
        using var client = await SignInAsync(host);

        var response = await client.PostAsJsonAsync("/api/v1/SmartDevices", NewDevice(identifier));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("UniqueDeviceIdentifier");
    }

    private static MqttServer CreateBroker(int port) =>
        new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointPort(port)
            .Build());

    private WebApplicationFactory<Program> StartHost(int mqttPort) =>
        _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("InitialAdmin:Username", "owner");
            builder.UseSetting("InitialAdmin:Password", _adminPassword);
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", mqttPort.ToString());
        });

    private async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/Auth/login",
            new { username = "owner", password = _adminPassword });
        response.StatusCode.Should().Be(HttpStatusCode.OK, "a fresh Production database must have a usable login");

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    private static object NewDevice(string identifier = DeviceId) => new
    {
        uniqueDeviceIdentifier = identifier,
        deviceFriendlyName = "Hallway lamp",
        manufacturerName = "Acme",
        deviceType = (int)DeviceCategory.Lighting
    };

    private static int UnusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(50);
        }
    }

    public void Dispose() => _factory.Dispose();
}

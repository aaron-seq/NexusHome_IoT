using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using MQTTnet.Server;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using NexusHome.IoT.Tests.Integration.Controllers;
using StackExchange.Redis;
using Xunit;

namespace NexusHome.IoT.Tests.Integration;

/// <summary>
/// What devices publish to <c>nexushome/devices/{id}/telemetry</c> and <c>/status</c> on a real
/// in-process broker, from the message to the database, the shadow and the signed-in clients.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "MqttIntake")]
public sealed class MqttIntakeTests : IAsyncLifetime
{
    private const string ApiClientId = "NexusHome-Server";
    private const string Meter = "meter-1";
    private const string Lamp = "lamp-1";

    private readonly int _port = UnusedPort();
    private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
    private readonly SmartDeviceWebApplicationFactory _factory = new();
    private readonly ManualClock _clock = new();
    private readonly LogCapture _log = new();
    private readonly ConcurrentQueue<string> _subscriptions = new();
    private readonly ConcurrentQueue<string> _topicsFromTheApi = new();
    private readonly ConcurrentQueue<(string Topic, string Payload)> _receivedByDevice = new();
    private readonly IMqttClient _device = new MqttFactory().CreateMqttClient();
    private MqttServer _broker = null!;

    public async Task InitializeAsync()
    {
        _broker = await StartBrokerAsync();
        _device.ApplicationMessageReceivedAsync += args =>
        {
            _receivedByDevice.Enqueue((args.ApplicationMessage.Topic, args.ApplicationMessage.ConvertPayloadToString()));
            return Task.CompletedTask;
        };
        await ConnectDeviceAsync();
    }

    [Fact]
    public async Task Telemetry_ReachesTheDatabaseTheShadowAndSignedInClients_WithinTwoSeconds()
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Meter);
        using var client = await SignInAsync(host);
        var updates = new ConcurrentQueue<(string DeviceId, string Status)>();
        await using var hub = await ConnectToHubAsync(host, client, updates);

        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 42.5 }""");

        await EventuallyAsync(() => !updates.IsEmpty, "a signed-in client must hear about it", seconds: 2);
        updates.Should().Equal((Meter, "online"));
        await EventuallyAsync(() => Reported(host, Meter).ContainsKey("powerConsumption"), "the shadow must be updated", seconds: 2);
        Reported(host, Meter)["powerConsumption"].ToString().Should().Be("42.5");
        var device = await client.GetFromJsonAsync<JsonElement>($"/api/Device/{Meter}");
        device.GetProperty("powerConsumption").GetDecimal().Should().Be(42.5m);
        device.GetProperty("isOnline").GetBoolean().Should().BeTrue();

        using var anonymous = host.CreateClient();
        (await anonymous.PostAsync("/hubs/deviceStatus/negotiate?negotiateVersion=1", content: null))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task MeasuredInterval_DeliveredTwice_CountsOnce()
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Meter);
        var end = _clock.Now.AddMinutes(-1);
        var payload = JsonSerializer.Serialize(new { interval = new { start = end.AddHours(-1), end, averageWatts = 500 } });

        await PublishAsync(Meter, "telemetry", payload);
        await PublishAsync(Meter, "telemetry", payload, message => message.Dup = true);
        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 7 }""");

        await EventuallyAsync(() => Read(host, Meter).CurrentPowerConsumption == 7, "the last message must arrive");
        var energy = Query(host, context => context.EnergyConsumptions.ToList());
        energy.Should().ContainSingle().Which.PowerConsumptionKilowattHours.Should().Be(0.5m);
    }

    [Fact]
    public async Task DeviceIdInThePayload_NeverOverridesTheOneInTheTopic()
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Meter, "victim");

        await PublishAsync(Meter, "telemetry", """{ "deviceId": "victim", "powerConsumption": 99 }""");

        await EventuallyAsync(() => Read(host, Meter).CurrentPowerConsumption == 99, "the topic names the device");
        Read(host, "victim").CurrentPowerConsumption.Should().Be(0);
        Read(host, "victim").IsCurrentlyOnline.Should().BeFalse();
        Reported(host, "victim").Should().BeEmpty();
    }

    [Theory]
    [InlineData(Meter, "telemetry", """{ "powerConsumption": "PRIVATE""", "not valid JSON")]
    [InlineData(Meter, "telemetry", """{ "powerConsumption": "PRIVATE" }""", "not valid JSON")]
    [InlineData(Meter, "telemetry", """{ "powerConsumption": 1e400, "x": "PRIVATE" }""", "not valid JSON")]
    [InlineData(Meter, "telemetry", """["PRIVATE"]""", "not valid JSON")]
    [InlineData(Meter, "telemetry", "null", "not valid JSON")]
    [InlineData(Meter, "telemetry", "", "not valid JSON")]
    [InlineData(Meter, "telemetry", """{ "powerConsumption": 100001, "x": "PRIVATE" }""", "PowerConsumption must be between")]
    [InlineData(Meter, "telemetry", """{ "powerConsumption": -1, "x": "PRIVATE" }""", "PowerConsumption must be between")]
    [InlineData(Meter, "telemetry", """{ "interval": { "averageWatts": 5 }, "x": "PRIVATE" }""", "Start field is required")]
    [InlineData(Meter, "telemetry", """{ "interval": { "start": "2026-01-02T00:00:00Z", "end": "2026-01-01T00:00:00Z", "averageWatts": 5 } }""", "End must be after start")]
    [InlineData("stranger", "telemetry", """{ "powerConsumption": 5, "x": "PRIVATE" }""", "no such device")]
    [InlineData("deleted", "telemetry", """{ "powerConsumption": 5, "x": "PRIVATE" }""", "no such device")]
    [InlineData("deleted", "status", """{ "state": "on" }""", "no such device")]
    [InlineData(Meter, "status", """{ "state": "offline", "x": "PRIVATE" }""", "neither on nor off")]
    [InlineData(Meter, "status", """{ "isActive": false }""", "neither on nor off")]
    [InlineData("two\nlines", "telemetry", """{ "powerConsumption": 5 }""", "identifier in the topic")]
    public async Task UnusableMessage_IsDroppedAndLoggedWithoutItsPayload(string deviceId, string kind, string payload, string reason)
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Meter, "deleted", "next");
        await UpdateAsync(host, "deleted", device => device.IsActive = false);

        await PublishAsync(deviceId, kind, payload);
        await PublishAsync("next", "telemetry", """{ "powerConsumption": 7 }""");

        await EventuallyAsync(() => Read(host, "next").CurrentPowerConsumption == 7, "the next message must still arrive");
        _log.Dropped.Should().ContainSingle().Which.Should().Contain(reason);
        _log.Dropped.Single().Should().NotContain("\n", "a device must not be able to forge log lines");
        _log.All.Should().NotContain(line => line.Contains("PRIVATE"));
        foreach (var untouched in new[] { Meter, "deleted" })
        {
            Read(host, untouched).CurrentPowerConsumption.Should().Be(0);
            Read(host, untouched).IsCurrentlyOnline.Should().BeFalse();
            Read(host, untouched).CurrentStatus.Should().Be(DeviceOperationalStatus.ActiveAndRunning);
        }
    }

    [Theory]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public async Task Message_IsAcceptedUpToFourKilobytes(int size, bool accepted)
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Meter, "next");

        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 5 }""".PadRight(size));
        await PublishAsync("next", "telemetry", """{ "powerConsumption": 7 }""");

        await EventuallyAsync(() => Read(host, "next").CurrentPowerConsumption == 7, "the next message must still arrive");
        Read(host, Meter).IsCurrentlyOnline.Should().Be(accepted);
        _log.Dropped.Should().HaveCount(accepted ? 0 : 1);
    }

    [Fact]
    public async Task StatusFromTheDevice_ConfirmsOnOrOffAndChangesNothingElse()
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Lamp);
        using var client = await SignInAsync(host);
        var updates = new ConcurrentQueue<(string DeviceId, string Status)>();
        await using var hub = await ConnectToHubAsync(host, client, updates);
        await PublishAsync(Lamp, "telemetry", """{ "powerConsumption": 9 }""");

        await PublishAsync(Lamp, "status", """{ "state": "off", "isActive": false, "deviceFriendlyName": "Renamed", "currentPowerConsumption": 1 }""");
        await EventuallyAsync(() => Read(host, Lamp).CurrentStatus == DeviceOperationalStatus.InactiveOrIdle, "the device says it is off");
        await PublishAsync(Lamp, "status", """{ "state": "on" }""");

        await EventuallyAsync(() => updates.Count == 3, "clients must hear about each report");
        updates.Should().Equal((Lamp, "online"), (Lamp, "off"), (Lamp, "on"));
        var stored = Read(host, Lamp);
        stored.CurrentStatus.Should().Be(DeviceOperationalStatus.ActiveAndRunning);
        stored.IsActive.Should().BeTrue();
        stored.DeviceFriendlyName.Should().Be(Lamp);
        stored.CurrentPowerConsumption.Should().Be(9);
        await EventuallyAsync(() => Reported(host, Lamp).GetValueOrDefault("state")?.ToString() == "on", "the shadow has the state");
        Reported(host, Lamp).Should().ContainKey("powerConsumption", "a status must not erase the last telemetry");
    }

    [Fact]
    public async Task RetainedMessages_FromBeforeTheApiStarted_DoNotMakeADeviceLookAlive()
    {
        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 50 }""", message => message.Retain = true);
        await PublishAsync(Meter, "status", """{ "state": "off" }""", message => message.Retain = true);
        await using var host = await StartHostAsync(services =>
            // First, so that the devices are known when the old messages arrive.
            services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(provider => new Seeder(provider, Meter, "next"))));

        // Sent with the retain flag too, but the API is listening, so this one is news.
        await PublishAsync("next", "telemetry", """{ "powerConsumption": 7 }""", message => message.Retain = true);

        await EventuallyAsync(() => Read(host, "next").CurrentPowerConsumption == 7, "a live message must arrive");
        await EventuallyAsync(() => _log.All.Count(line => line.Contains("retained")) >= 2, "the old messages must have arrived too");
        Read(host, Meter).IsCurrentlyOnline.Should().BeFalse();
        Read(host, Meter).CurrentPowerConsumption.Should().Be(0);
        Read(host, Meter).CurrentStatus.Should().Be(DeviceOperationalStatus.ActiveAndRunning);
    }

    [Fact]
    public async Task Telemetry_ArrivesWhenTheBrokerStartsLate_AndAfterItDropsTheApi()
    {
        await _device.DisconnectAsync();
        await _broker.StopAsync();
        _broker.Dispose();
        await using var host = await StartHostAsync(waitForSubscriptions: false);
        await SeedAsync(host, Meter);

        _broker = await StartBrokerAsync();
        await EventuallyAsync(IsSubscribed, "the API must subscribe once the broker is there", seconds: 30);
        await ConnectDeviceAsync();
        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 1 }""");
        await EventuallyAsync(() => Read(host, Meter).CurrentPowerConsumption == 1, "telemetry must arrive");

        _subscriptions.Clear();
        await _broker.DisconnectClientAsync(
            host.Services.GetRequiredService<IMqttClientService>().ClientIdentifier, MqttDisconnectReasonCode.AdministrativeAction);
        await EventuallyAsync(IsSubscribed, "the API must subscribe again after a reconnect", seconds: 30);
        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 2 }""");
        await EventuallyAsync(() => Read(host, Meter).CurrentPowerConsumption == 2, "telemetry must arrive again");
    }

    // From .NET 10 on, the host may connect before the background part of the intake runs.
    [Fact]
    public async Task IntakeThatStartsAfterTheConnection_SubscribesThenAndAtTheNextOne()
    {
        var topics = new ConcurrentQueue<string>();
        var mqtt = new Mock<IMqttClientService>();
        mqtt.SetupGet(client => client.IsConnected).Returns(true);
        mqtt.Setup(client => client.SubscribeAsync(It.IsAny<string>(),
                It.IsAny<Func<string, ReadOnlyMemory<byte>, bool, Task>>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string topic, Func<string, ReadOnlyMemory<byte>, bool, Task> _, int _, CancellationToken _) => topics.Enqueue(topic))
            .Returns(Task.CompletedTask);
        using var intake = new MqttIntakeService(mqtt.Object, new ServiceCollection().BuildServiceProvider(),
            Mock.Of<IHubContext<SmartDeviceStatusHub>>(), _clock, NullLogger<MqttIntakeService>.Instance);

        await intake.StartAsync(CancellationToken.None);
        var atStart = topics.ToArray();
        await mqtt.RaiseAsync(client => client.ConnectionEstablished += null);
        await intake.StopAsync(CancellationToken.None);

        atStart.Should().BeEquivalentTo("nexushome/devices/+/telemetry", "nexushome/devices/+/status");
        topics.Should().HaveCount(4);
    }

    [Fact]
    public async Task SubscriptionThatTheBrokerRefuses_IsLogged_AndTheOtherOneStillWorks()
    {
        _broker.InterceptingSubscriptionAsync += args =>
        {
            if (args.TopicFilter.Topic.EndsWith("/status", StringComparison.Ordinal))
            {
                args.Response.ReasonCode = MqttSubscribeReasonCode.UnspecifiedError;
                args.ProcessSubscription = false;
            }

            return Task.CompletedTask;
        };
        await using var host = await StartHostAsync(waitForSubscriptions: false);
        await SeedAsync(host, Meter);

        await EventuallyAsync(() => _subscriptions.Contains("nexushome/devices/+/telemetry"), "one subscription is allowed");
        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 3 }""");
        await EventuallyAsync(() => Read(host, Meter).CurrentPowerConsumption == 3, "a refusal must not end the connection");
        await EventuallyAsync(() => _log.Warnings.Any(line => line.Contains("refused") && line.Contains("+/status")),
            "a subscription that brings nothing must not look successful", seconds: 5);
        _log.All.Should().ContainSingle(line => line.Contains("accepted the subscription"))
            .Which.Should().Contain("+/telemetry");
    }

    [Fact]
    public async Task SecondInstanceWithTheSameConfiguration_DoesNotReplaceTheFirst()
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Meter);
        using var second = new MqttFactory().CreateMqttClient();
        await second.ConnectAsync(new MqttClientOptionsBuilder().WithClientId(ApiClientId).WithTcpServer("127.0.0.1", _port).Build());

        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 3 }""");

        await EventuallyAsync(() => Read(host, Meter).CurrentPowerConsumption == 3, "the first must still be connected", seconds: 5);
    }

    [Fact]
    public async Task StateThatTheDeviceConfirms_WinsOverTheOneThatAToggleAssumes()
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Lamp);
        _broker.InterceptingPublishAsync += async args =>
        {
            if (args.ApplicationMessage.Topic.EndsWith("/cmd", StringComparison.Ordinal))
            {
                // It stays on, and says so before the API knows that the broker has the command.
                await PublishAsync(Lamp, "status", """{ "state": "on" }""");
                await Task.Delay(500);
            }
        };
        using var scope = host.Services.CreateScope();

        var toldToBeOn = await scope.ServiceProvider.GetRequiredService<ISmartDeviceManager>()
            .ToggleDeviceAsync(Read(host, Lamp).Id);

        toldToBeOn.Should().BeFalse();
        await EventuallyAsync(() => Reported(host, Lamp).GetValueOrDefault("state")?.ToString() == "on", "the answer must be saved");
        Read(host, Lamp).IsSwitchedOn.Should().BeTrue("the device knows better than the API");
    }

    [Fact]
    public async Task Commands_ReachTheSubscribedDevice_AndTheApiPublishesNothingElse()
    {
        await using var host = await StartHostAsync();
        using var client = await SignInAsync(host);
        await _device.SubscribeAsync($"nexushome/devices/{Lamp}/cmd");
        (await client.PostAsJsonAsync("/api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = Lamp,
            deviceFriendlyName = "Hallway lamp",
            manufacturerName = "Acme",
            deviceType = (int)DeviceCategory.Lighting
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        await PublishAsync(Lamp, "telemetry", """{ "powerConsumption": 9 }""");
        await EventuallyAsync(() => Read(host, Lamp).IsCurrentlyOnline, "only an online device takes commands");

        var toggle = await client.PostAsync($"/api/v1/SmartDevices/{Lamp}/toggle", content: null);
        var command = await client.PostAsJsonAsync($"/api/v1/SmartDevices/{Lamp}/commands", new { commandType = "dim" });

        toggle.StatusCode.Should().Be(HttpStatusCode.Accepted);
        command.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await EventuallyAsync(() => _receivedByDevice.Count == 2, "both commands must reach the device");
        _receivedByDevice.Select(message => JsonSerializer.Deserialize<JsonElement>(message.Payload).GetProperty("Command").GetString())
            .Should().Equal("off", "dim");
        _topicsFromTheApi.Distinct().Should().Equal($"nexushome/devices/{Lamp}/cmd");
        _log.Dropped.Should().BeEmpty();
    }

    [Fact]
    public async Task DeviceWithASlashInItsIdentifier_GetsNoMessageOnAnotherTopic()
    {
        const string oldIdentifier = "attic/meter";
        await using var host = await StartHostAsync();
        await SeedAsync(host, oldIdentifier);
        using var scope = host.Services.CreateScope();

        var switchedOn = await scope.ServiceProvider.GetRequiredService<ISmartDeviceManager>()
            .ToggleDeviceAsync(Read(host, oldIdentifier).Id);

        switchedOn.Should().BeNull("the identifier would add a level to the topic");
        Read(host, oldIdentifier).CurrentStatus.Should().Be(DeviceOperationalStatus.ActiveAndRunning);
        _topicsFromTheApi.Should().BeEmpty();
    }

    // SQL Server finds the device in any case, but MQTT topics are case-sensitive: this sender would get no commands.
    [Fact]
    public async Task IdentifierInAnotherCase_IsNotTheDevice()
    {
        var saves = new ConcurrentQueue<string>();
        await using var host = await StartHostAsync(services => services.AddScoped(_ => Manager(deviceId =>
        {
            saves.Enqueue(deviceId);
            return Task.CompletedTask;
        })));

        await PublishAsync(Meter.ToUpperInvariant(), "telemetry", "{}");
        await PublishAsync("next", "telemetry", "{}");

        await EventuallyAsync(() => saves.Contains("next"), "the next message must still arrive");
        saves.Should().Equal("next");
        _log.Dropped.Should().ContainSingle().Which.Should().Contain("no such device");
    }

    [Theory]
    [InlineData("telemetry")]
    [InlineData("status")]
    public async Task BytesThatAreNotText_AreDroppedLikeOtherInvalidInput(string kind)
    {
        await using var host = await StartHostAsync();
        await SeedAsync(host, Meter);
        byte[] payload = [.. "{ \"state\": \""u8, 0xFF, .. "\", \"deviceId\": \""u8, 0xFF, .. "\" }"u8];

        await PublishAsync(Meter, kind, "", message => message.PayloadSegment = payload);

        await EventuallyAsync(() => _log.Dropped.Any(line => line.Contains("not valid JSON")), "it must be dropped as invalid");
        Read(host, Meter).IsCurrentlyOnline.Should().BeFalse();
    }

    [Fact]
    public async Task SlowDatabase_HoldsUpNoCommands_AndTheQueueStaysBounded()
    {
        var database = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saves = new ConcurrentQueue<string>();
        await using var host = await StartHostAsync(services => services.AddScoped(_ => Manager(async deviceId =>
        {
            saves.Enqueue(deviceId);
            await database.Task;
        })));
        await _device.SubscribeAsync("nexushome/devices/+/cmd");

        for (var i = 0; i < 1500; i++)
        {
            await PublishAsync($"device-{i}", "telemetry", "{}");
        }

        await PublishAsync(Meter, "telemetry", new string(' ', 5000));
        await EventuallyAsync(() => _log.Dropped.Any(line => line.Contains("larger than")), "the API must keep reading");
        await host.Services.GetRequiredService<IMqttClientService>().PublishAsync($"nexushome/devices/{Lamp}/cmd", "{}");
        await EventuallyAsync(() => !_receivedByDevice.IsEmpty, "a command must not wait for the database");
        saves.Should().ContainSingle("reports are saved one after the other");
        _log.Dropped.Should().Contain(line => line.Contains("waiting for the database"));

        database.SetResult();

        await EventuallyAsync(() => saves.Count >= 1001, "what was queued must be saved");
        await Task.Delay(200);
        saves.Should().HaveCount(1001, "one was being saved and 1000 can wait");
    }

    [Fact]
    public async Task NoisyDevice_FloodsNeitherTheLogNorTheDatabase()
    {
        var saves = new ConcurrentQueue<string>();
        await using var host = await StartHostAsync(services => services.AddScoped(_ => Manager(deviceId =>
        {
            saves.Enqueue(deviceId);
            return Task.CompletedTask;
        })));

        for (var i = 0; i < 100; i++)
        {
            await PublishAsync("noisy", "telemetry", "nonsense");
        }

        for (var i = 0; i < 1000; i++)
        {
            await PublishAsync("noisy", "telemetry", "{}");
        }

        await PublishAsync("calm", "telemetry", "{}");

        await EventuallyAsync(() => saves.Contains("calm"), "other devices must get through");
        saves.Count(id => id == "noisy").Should().BeInRange(100, 400);
        _log.Dropped.Should().HaveCount(2, "one line says it is not JSON and one that there are too many");

        _clock.Now += TimeSpan.FromMinutes(2);
        await PublishAsync("calm", "telemetry", "nonsense");

        await EventuallyAsync(() => _log.Dropped.Count() == 3, "the next one after a while is logged again");
        _log.Dropped.Last().Should().Contain("99 more");
    }

    [Fact]
    public async Task ReportThatCannotBeSaved_IsLoggedAndTheNextOneStillArrives()
    {
        var saves = new ConcurrentQueue<string>();
        await using var host = await StartHostAsync(services => services.AddScoped(_ => Manager(deviceId =>
        {
            saves.Enqueue(deviceId);
            return deviceId == Meter ? throw new InvalidOperationException("The database is away") : Task.CompletedTask;
        })));

        await PublishAsync(Meter, "telemetry", "{}");
        await PublishAsync("next", "telemetry", "{}");

        await EventuallyAsync(() => saves.Contains("next"), "one failure must not stop the intake");
        _log.Dropped.Should().ContainSingle().Which.Should().Contain("could not be saved");
        Reported(host, Meter).Should().BeEmpty("the shadow must not claim what the database does not have");
    }

    [Fact]
    public async Task UpdatesThatNobodyTakes_AreDroppedWithALogLine()
    {
        var hub = new Mock<IHubContext<SmartDeviceStatusHub>>();
        hub.Setup(context => context.Clients.All.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource().Task);
        await using var host = await StartHostAsync(services =>
        {
            services.AddSingleton(hub.Object);
            services.AddScoped(_ => Manager(_ => Task.CompletedTask));
        });

        for (var i = 0; i < 1100; i++)
        {
            await PublishAsync($"device-{i}", "telemetry", "{}");
        }

        await EventuallyAsync(() => _log.Warnings.Any(line => line.Contains("too many updates are waiting")), "it must not go unnoticed");
        _log.Warnings.Should().ContainSingle(line => line.Contains("too many updates are waiting"));
    }

    // Without the Redis backplane of SignalR. With it, clients hear nothing either while Redis is away.
    [Fact]
    public async Task ShadowFailure_LosesNoReadingAndClientsStillHearOfIt()
    {
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(connection => connection.GetDatabase(It.IsAny<int>(), It.IsAny<object>()))
            .Throws(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis is away"));
        await using var host = await StartHostAsync(services => services.AddSingleton(redis.Object));
        await SeedAsync(host, Meter);
        using var client = await SignInAsync(host);
        var updates = new ConcurrentQueue<(string DeviceId, string Status)>();
        await using var hub = await ConnectToHubAsync(host, client, updates);

        await PublishAsync(Meter, "telemetry", """{ "powerConsumption": 5 }""");

        await EventuallyAsync(() => !updates.IsEmpty, "clients must hear about it without the shadow");
        Read(host, Meter).CurrentPowerConsumption.Should().Be(5);
    }

    [Fact]
    public async Task ReportsAlreadyReceived_AreSavedBeforeTheApiStops()
    {
        var saves = new ConcurrentQueue<string>();
        var host = await StartHostAsync(services => services.AddScoped(_ => Manager(async deviceId =>
        {
            await Task.Delay(100);
            saves.Enqueue(deviceId);
        })));
        for (var i = 0; i < 20; i++)
        {
            await PublishAsync($"device-{i}", "telemetry", "{}");
        }

        await PublishAsync(Meter, "telemetry", new string(' ', 5000));
        await EventuallyAsync(() => _log.Dropped.Any(line => line.Contains("larger than")), "all messages must be received");
        var stopping = Stopwatch.StartNew();

        await host.DisposeAsync();

        saves.Should().HaveCount(20);
        stopping.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task ShadowWithoutRedis_RemembersWhatWasReportedAndWanted()
    {
        var shadow = new DeviceShadowService(NullLogger<DeviceShadowService>.Instance);

        await shadow.UpdateReportedStateAsync(Lamp, new() { ["powerConsumption"] = 5m, ["state"] = "off" });
        await shadow.UpdateReportedStateAsync(Lamp, new() { ["state"] = "on" });
        await shadow.UpdateDesiredStateAsync(Lamp, new() { ["state"] = "off" });

        var (reported, desired) = await shadow.GetShadowAsync(Lamp);
        reported.ToDictionary(p => p.Key, p => p.Value.ToString()).Should().Equal(
            new Dictionary<string, string?> { ["powerConsumption"] = "5", ["state"] = "on" });
        desired["state"].ToString().Should().Be("off");
        (await shadow.GetShadowAsync(Meter)).Reported.Should().BeEmpty();
    }

    private static ISmartDeviceManager Manager(Func<string, Task> save)
    {
        var manager = new Mock<ISmartDeviceManager>();
        manager.Setup(m => m.GetDeviceByIdAsync(It.IsAny<string>()))
            .ReturnsAsync((string deviceId) => new SmartHomeDevice { UniqueDeviceIdentifier = deviceId.ToLowerInvariant() });
        manager.Setup(m => m.SaveTelemetryAsync(It.IsAny<DeviceTelemetryRequest>()))
            .Returns(async (DeviceTelemetryRequest telemetry) =>
            {
                await save(telemetry.DeviceId);
                return true;
            });
        return manager.Object;
    }

    private async Task<WebApplicationFactory<Program>> StartHostAsync(
        Action<IServiceCollection>? configure = null, bool waitForSubscriptions = true)
    {
        var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("InitialAdmin:Password", _adminPassword);
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", _port.ToString());
            builder.UseSetting("MqttBroker:ClientId", ApiClientId);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILoggerFactory>(_log);
                services.AddSingleton<TimeProvider>(_clock);
                configure?.Invoke(services);
            });
        });
        _ = host.Services; // Starts it
        if (waitForSubscriptions)
        {
            await EventuallyAsync(IsSubscribed, "the API must listen to devices", seconds: 10);
        }

        return host;
    }

    private bool IsSubscribed() =>
        _subscriptions.Contains("nexushome/devices/+/telemetry") && _subscriptions.Contains("nexushome/devices/+/status");

    private async Task<MqttServer> StartBrokerAsync()
    {
        var broker = new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointPort(_port)
            .WithMaxPendingMessagesPerClient(10_000)
            .Build());
        broker.ClientSubscribedTopicAsync += args =>
        {
            _subscriptions.Enqueue(args.TopicFilter.Topic);
            return Task.CompletedTask;
        };
        broker.InterceptingPublishAsync += args =>
        {
            if (args.ClientId.StartsWith(ApiClientId, StringComparison.Ordinal))
            {
                _topicsFromTheApi.Enqueue(args.ApplicationMessage.Topic);
            }

            return Task.CompletedTask;
        };
        await broker.StartAsync();
        return broker;
    }

    private Task ConnectDeviceAsync() =>
        _device.ConnectAsync(new MqttClientOptionsBuilder().WithClientId("device").WithTcpServer("127.0.0.1", _port).Build());

    private Task PublishAsync(string deviceId, string kind, string payload, Action<MqttApplicationMessage>? change = null)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic($"nexushome/devices/{deviceId}/{kind}")
            .WithPayload(Encoding.UTF8.GetBytes(payload))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        change?.Invoke(message);
        return _device.PublishAsync(message);
    }

    private async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "admin", password = _adminPassword });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    private static async Task<HubConnection> ConnectToHubAsync(
        WebApplicationFactory<Program> host, HttpClient client, ConcurrentQueue<(string DeviceId, string Status)> updates)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(host.Server.BaseAddress, "/hubs/deviceStatus"), options =>
            {
                // The in-memory server has no WebSockets.
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult(client.DefaultRequestHeaders.Authorization!.Parameter);
            })
            .Build();
        // The arguments that NexusHome.Web listens for.
        hub.On<string, string>("ReceiveStatusUpdate", (deviceId, status) => updates.Enqueue((deviceId, status)));
        await hub.StartAsync();
        return hub;
    }

    private static T Query<T>(WebApplicationFactory<Program> host, Func<SmartHomeDbContext, T> query)
    {
        using var scope = host.Services.CreateScope();
        return query(scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>());
    }

    private static SmartHomeDevice Read(WebApplicationFactory<Program> host, string deviceId) =>
        Query(host, context => context.SmartDevices.AsNoTracking().Single(d => d.UniqueDeviceIdentifier == deviceId));

    private static Dictionary<string, object> Reported(WebApplicationFactory<Program> host, string deviceId)
    {
        using var scope = host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DeviceShadowService>().GetShadowAsync(deviceId).GetAwaiter().GetResult().Reported;
    }

    private static Task SeedAsync(WebApplicationFactory<Program> host, params string[] deviceIds) =>
        new Seeder(host.Services, deviceIds).StartAsync(CancellationToken.None);

    private static Task UpdateAsync(WebApplicationFactory<Program> host, string deviceId, Action<SmartHomeDevice> change) =>
        Query(host, async context =>
        {
            change(context.SmartDevices.Single(d => d.UniqueDeviceIdentifier == deviceId));
            await context.SaveChangesAsync();
        });

    /// <summary>Waits for the condition, then asserts it, so that a missing feature fails an assertion.</summary>
    private static async Task EventuallyAsync(Func<bool> condition, string because, int seconds = 15)
    {
        var waiting = Stopwatch.StartNew();
        while (!condition() && waiting.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            await Task.Delay(20);
        }

        condition().Should().BeTrue(because);
    }

    private static int UnusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async Task DisposeAsync()
    {
        _device.Dispose();
        await _factory.DisposeAsync();
        _broker.Dispose();
    }

    private sealed class Seeder(IServiceProvider services, params string[] deviceIds) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            using var scope = services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
            context.SmartDevices.AddRange(deviceIds.Select(id => new SmartHomeDevice
            {
                UniqueDeviceIdentifier = id,
                DeviceFriendlyName = id,
                ManufacturerName = "Acme",
                DeviceType = DeviceCategory.EnergyMonitoring,
                CurrentStatus = DeviceOperationalStatus.ActiveAndRunning
            }));
            await context.SaveChangesAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Takes the place of Serilog, which writes to the console only.</summary>
    private sealed class LogCapture : ILoggerFactory, ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Text)> _lines = new();

        public IEnumerable<string> All => _lines.Select(line => line.Text);

        public IEnumerable<string> Warnings =>
            _lines.Where(line => line.Level >= LogLevel.Warning).Select(line => line.Text);

        public IEnumerable<string> Dropped => Warnings.Where(line => line.Contains("was dropped"));

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue((level, formatter(state, exception)));

        public void Dispose() { }
    }
}

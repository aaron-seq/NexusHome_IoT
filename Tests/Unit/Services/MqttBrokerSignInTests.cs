using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using NexusHome.IoT.Infrastructure.Configuration;
using NexusHome.IoT.Infrastructure.Services;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Services;

/// <summary>
/// The supplied broker refuses anonymous clients, so the API must present the
/// configured login. Uses an in-process broker with the same rule.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "MqttClient")]
public class MqttBrokerSignInTests
{
    [Theory]
    [InlineData("api", "right", true)]
    [InlineData("api", "wrong", false)]
    [InlineData("", "", false)]
    public async Task Connect_SucceedsOnlyWithTheBrokerLogin(string username, string password, bool expected)
    {
        var port = UnusedPort();
        using var broker = new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointPort(port)
            .Build());
        var refused = new TaskCompletionSource();
        broker.ValidatingConnectionAsync += args =>
        {
            if (args.UserName != "api" || args.Password != "right")
            {
                args.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                refused.TrySetResult();
            }

            return Task.CompletedTask;
        };
        await broker.StartAsync();

        using var client = new EnhancedMqttClientService(
            NullLogger<EnhancedMqttClientService>.Instance,
            Options.Create(new MqttBrokerSettings
            {
                Host = "127.0.0.1",
                Port = port,
                Username = username,
                Password = password
            }));

        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connecting = client.ConnectAsync(patience.Token);

        if (!expected)
        {
            // A refused client keeps retrying, so stop it once the broker has said no.
            await refused.Task.WaitAsync(TimeSpan.FromSeconds(20));
            patience.CancelAfter(TimeSpan.FromSeconds(1));
        }

        (await connecting).Should().Be(expected);
    }

    private static int UnusedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

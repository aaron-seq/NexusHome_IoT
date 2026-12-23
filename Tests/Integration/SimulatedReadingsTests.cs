using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexusHome.IoT.Infrastructure.Services;
using NexusHome.IoT.Tests.Integration.Controllers;
using Xunit;

namespace NexusHome.IoT.Tests.Integration;

[Trait("Category", "Integration")]
[Trait("Component", "DeviceDataCollectionService")]
public sealed class SimulatedReadingsTests : IClassFixture<SmartDeviceWebApplicationFactory>
{
    private readonly SmartDeviceWebApplicationFactory _factory;

    public SimulatedReadingsTests(SmartDeviceWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData("Development", 1)]
    [InlineData("Production", 0)]
    public void SimulatedReadingWorker_IsRegisteredOnlyInDevelopment(string environment, int expectedWorkers)
    {
        using var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            // Nothing listens on this port, so the test never reaches a real broker.
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", "1");
        });

        var hostedServices = host.Services.GetServices<IHostedService>().ToList();

        hostedServices.OfType<MqttConnectionService>().Should().ContainSingle("the other workers run everywhere");
        hostedServices.OfType<DeviceDataCollectionService>().Should().HaveCount(expectedWorkers);
    }
}

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Services;

[Trait("Category", "Unit")]
[Trait("Component", "DeviceDataCollectionService")]
public sealed class DeviceDataCollectionServiceTests
{
    [Theory]
    [InlineData("Development", 0.12)]
    [InlineData("Production", 0.0)]
    public async Task SimulatedReading_HasACostOnlyInDevelopment(string environment, double costPerKwh)
    {
        var databaseName = $"DataCollection_{Guid.NewGuid()}";
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Mock.Of<IHostEnvironment>(host => host.EnvironmentName == environment))
            .AddDbContext<SmartHomeDbContext>(options => options.UseInMemoryDatabase(databaseName))
            .BuildServiceProvider();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        context.SmartDevices.Add(new SmartHomeDevice
        {
            UniqueDeviceIdentifier = "heater-01",
            DeviceFriendlyName = "Heater",
            ManufacturerName = "Acme",
            IsCurrentlyOnline = true,
            CurrentPowerConsumption = 1500
        });
        await context.SaveChangesAsync();
        using var service = ActivatorUtilities.CreateInstance<DeviceDataCollectionService>(provider);

        await service.StartAsync(CancellationToken.None);
        var reading = await FirstReadingAsync(context);
        await service.StopAsync(CancellationToken.None);

        reading.PowerConsumptionKilowattHours.Should().BePositive();
        reading.CostEstimate.Should().Be(reading.PowerConsumptionKilowattHours * (decimal)costPerKwh);
    }

    private static async Task<DeviceEnergyConsumption> FirstReadingAsync(SmartHomeDbContext context)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (await context.EnergyConsumptions.AsNoTracking().FirstOrDefaultAsync() is { } reading)
            {
                return reading;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The service saved no reading.");
    }
}

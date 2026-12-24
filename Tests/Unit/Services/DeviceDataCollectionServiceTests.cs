using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Services;

[Trait("Category", "Unit")]
[Trait("Component", "DeviceDataCollectionService")]
public sealed class DeviceDataCollectionServiceTests
{
    [Fact]
    public async Task SimulatedReading_HasACost()
    {
        var databaseName = $"DataCollection_{Guid.NewGuid()}";
        await using var provider = new ServiceCollection()
            .AddLogging()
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
        // One minute at 1500 W, give or take the random half watt.
        reading.PowerConsumptionKilowattHours.Should().BeApproximately(1.5m / 60, 0.0001m);
        reading.CostEstimate.Should().Be(reading.PowerConsumptionKilowattHours * 0.12m);
    }

    [Fact]
    public async Task DeviceOfAUserAndDeletedDevice_AreNotSimulated()
    {
        var databaseName = $"DataCollection_{Guid.NewGuid()}";
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddDbContext<SmartHomeDbContext>(options => options.UseInMemoryDatabase(databaseName))
            .BuildServiceProvider();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        var lastReport = DateTime.UtcNow.AddHours(-1);
        SmartHomeDevice Device(string id, string? owner) => new()
        {
            UniqueDeviceIdentifier = id,
            DeviceFriendlyName = id,
            ManufacturerName = "Acme",
            CreatedByUserId = owner,
            IsCurrentlyOnline = true,
            LastCommunicationTime = lastReport
        };
        var real = Device("real-meter", owner: "1");
        var deleted = Device("deleted-meter", owner: null);
        deleted.IsActive = false;
        var demo = Device("demo-meter", owner: null);
        // The service goes through the devices in this order.
        context.SmartDevices.Add(real);
        await context.SaveChangesAsync();
        context.SmartDevices.Add(deleted);
        await context.SaveChangesAsync();
        context.SmartDevices.Add(demo);
        await context.SaveChangesAsync();
        using var service = ActivatorUtilities.CreateInstance<DeviceDataCollectionService>(provider);

        await service.StartAsync(CancellationToken.None);
        await FirstReadingAsync(context);
        await service.StopAsync(CancellationToken.None);

        (await context.EnergyConsumptions.AsNoTracking().Select(reading => reading.SmartHomeDeviceId).ToListAsync())
            .Should().Equal(demo.Id);
        (await context.SmartDevices.AsNoTracking().SingleAsync(device => device.Id == real.Id))
            .LastCommunicationTime.Should().Be(lastReport, "nothing came from the device itself");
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

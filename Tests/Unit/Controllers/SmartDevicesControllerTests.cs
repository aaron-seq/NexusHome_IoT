using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NexusHome.IoT.API.Controllers;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using System.Text.Json;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Controllers;

public class SmartDevicesControllerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SmartHomeDbContext _context;
    private readonly SmartDevicesController _controller;

    public SmartDevicesControllerTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<SmartHomeDbContext>()
            .UseSqlite(_connection)
            .Options;
        _context = new SmartHomeDbContext(options);
        _context.Database.EnsureCreated();

        var mqtt = new Mock<IMqttClientService>();
        mqtt.Setup(client => client.PublishAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var manager = new SmartDeviceManager(
            _context,
            NullLogger<SmartDeviceManager>.Instance,
            mqtt.Object);
        _controller = new SmartDevicesController(manager, NullLogger<SmartDevicesController>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task RegisterDeviceAsync_ActiveDuplicateIdentifier_ReturnsConflictAndKeepsStoredDevice()
    {
        var existing = Device("duplicate-device", "Original Name");
        _context.SmartDevices.Add(existing);
        await _context.SaveChangesAsync();

        var result = await _controller.RegisterDeviceAsync(Device("duplicate-device", "Replacement Name"));

        var conflict = result.Result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonSerializer.Serialize(conflict.Value).Should().Contain("duplicate-device").And.Contain("already exists");
        await AssertStoredDeviceUnchanged(existing.Id, "duplicate-device", "Original Name");
    }

    [Fact]
    public async Task RegisterDeviceAsync_InactiveDuplicateIdentifier_ReturnsConflictAndKeepsStoredDevice()
    {
        var existing = Device("inactive-duplicate", "Original Name");
        existing.IsActive = false;
        _context.SmartDevices.Add(existing);
        await _context.SaveChangesAsync();

        var result = await _controller.RegisterDeviceAsync(Device("inactive-duplicate", "Replacement Name"));

        var conflict = result.Result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonSerializer.Serialize(conflict.Value).Should().Contain("inactive-duplicate").And.Contain("already exists");
        await AssertStoredDeviceUnchanged(existing.Id, "inactive-duplicate", "Original Name");
    }

    private async Task AssertStoredDeviceUnchanged(int id, string identifier, string friendlyName)
    {
        var stored = await _context.SmartDevices.AsNoTracking().ToListAsync();
        stored.Should().ContainSingle();
        stored[0].Id.Should().Be(id);
        stored[0].UniqueDeviceIdentifier.Should().Be(identifier);
        stored[0].DeviceFriendlyName.Should().Be(friendlyName);
    }

    private static SmartHomeDevice Device(string identifier, string friendlyName) => new()
    {
        UniqueDeviceIdentifier = identifier,
        DeviceFriendlyName = friendlyName,
        DeviceType = DeviceCategory.Lighting,
        ManufacturerName = "Tests"
    };
}

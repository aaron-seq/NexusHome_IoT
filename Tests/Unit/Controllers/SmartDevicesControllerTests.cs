using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NexusHome.IoT.API.Controllers;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Controllers;

public class SmartDevicesControllerTests : IDisposable
{
    private const string CallerId = "7";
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
            mqtt.Object,
            new DeviceConnectivity(TimeProvider.System, TimeSpan.FromMinutes(5)));
        _controller = new SmartDevicesController(manager)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("id", CallerId)], "Test"))
                }
            }
        };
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

    [Fact]
    public async Task RegisterDeviceAsync_IgnoresServerManagedFieldsInTheRequest()
    {
        var device = Device("new-device", "New Name");
        device.Id = 777;
        device.CreatedByUserId = "someone-else";
        device.ModifiedByUserId = "someone-else";
        device.RowVersion = [1, 2, 3];
        device.UpdatedAt = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        device.EnergyConsumptionHistory.Add(new DeviceEnergyConsumption());
        device.MaintenanceHistory.Add(new DeviceMaintenanceRecord());
        device.GeneratedAlerts.Add(new DeviceAlert());
        device.TelemetryReadings.Add(new DeviceTelemetryReading());
        device.AssociatedAutomationRules.Add(new IntelligentAutomationRule { Name = "Linked rule" });

        var result = await _controller.RegisterDeviceAsync(device);

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        var stored = await _context.SmartDevices.AsNoTracking().SingleAsync();
        using var all = new AssertionScope();
        stored.Id.Should().NotBe(777);
        stored.CreatedByUserId.Should().Be(CallerId);
        stored.ModifiedByUserId.Should().BeNull();
        stored.RowVersion.Should().BeEmpty();
        stored.UpdatedAt.Should().Be(stored.CreatedAt);
        (await _context.EnergyConsumptions.CountAsync()).Should().Be(0);
        (await _context.MaintenanceRecords.CountAsync()).Should().Be(0);
        (await _context.DeviceAlerts.CountAsync()).Should().Be(0);
        (await _context.Set<DeviceTelemetryReading>().CountAsync()).Should().Be(0);
        (await _context.AutomationRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RegisterDeviceAsync_IdOfAnotherDevice_StoresANewDevice()
    {
        var existing = Device("first-device", "First Name");
        _context.SmartDevices.Add(existing);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var device = Device("second-device", "Second Name");
        device.Id = existing.Id;

        var result = await _controller.RegisterDeviceAsync(device);

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        var names = await _context.SmartDevices.AsNoTracking().OrderBy(d => d.Id).Select(d => d.DeviceFriendlyName).ToListAsync();
        names.Should().Equal("First Name", "Second Name");
    }

    [Fact]
    public async Task RegisterDeviceAsync_OtherDatabaseError_IsNotReportedAsADuplicate()
    {
        await _context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER refuse_devices BEFORE INSERT ON SmartDevices BEGIN SELECT RAISE(ABORT, 'refused'); END");

        var register = () => _controller.RegisterDeviceAsync(Device("new-device", "New Name"));

        await register.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task UpdateDeviceAsync_DatabaseError_IsLeftToTheErrorHandler()
    {
        _context.SmartDevices.Add(Device("lamp", "Lamp"));
        await _context.SaveChangesAsync();
        await _context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER refuse_updates BEFORE UPDATE ON SmartDevices BEGIN SELECT RAISE(ABORT, 'refused'); END");

        var update = () => _controller.UpdateDeviceAsync("lamp", Device("lamp", "New Name"));

        await update.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task DeleteDeviceAsync_KeepsTheReadingsAndLinkedRules()
    {
        var device = Device("lamp", "Lamp");
        device.EnergyConsumptionHistory.Add(new DeviceEnergyConsumption { MeasurementTimestamp = DateTime.UtcNow });
        device.AssociatedAutomationRules.Add(new IntelligentAutomationRule { Name = "Linked rule" });
        _context.SmartDevices.Add(device);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _controller.DeleteDeviceAsync("lamp");

        result.Should().BeOfType<NoContentResult>();
        using var all = new AssertionScope();
        (await _context.SmartDevices.CountAsync(d => d.IsActive)).Should().Be(0);
        (await _context.EnergyConsumptions.CountAsync()).Should().Be(1);
        (await _context.AutomationRules.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task GetDevicesAsync_FiltersAndPagesInTheDatabase()
    {
        var deleted = Device("lamp-0", "Same Name");
        deleted.IsActive = false;
        var plug = Device("plug", "Same Name");
        plug.DeviceType = DeviceCategory.SmartPlug;
        _context.SmartDevices.AddRange(deleted, Device("lamp-1", "Same Name"), plug, Device("lamp-2", "Same Name"));
        await _context.SaveChangesAsync();

        var result = await _controller.GetDevicesAsync(DeviceCategory.Lighting, pageNumber: 2, pageSize: 1);

        var page = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<PagedResponse<SmartHomeDevice>>().Subject;
        page.Items.Should().ContainSingle().Which.UniqueDeviceIdentifier.Should().Be("lamp-2");
        (page.TotalCount, page.TotalPages).Should().Be((2, 2));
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

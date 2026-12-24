using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

[Trait("Category", "Unit")]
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
        _controller = CreateController(_context);
    }

    private static SmartDevicesController CreateController(SmartHomeDbContext context, Mock<IMqttClientService>? mqtt = null)
    {
        mqtt ??= new Mock<IMqttClientService>();
        var manager = new SmartDeviceManager(
            context,
            NullLogger<SmartDeviceManager>.Instance,
            mqtt.Object,
            new DeviceConnectivity(TimeProvider.System, TimeSpan.FromMinutes(5)));
        return new SmartDevicesController(manager)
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
    public async Task RegisterDeviceAsync_IdentifierOfADeletedDevice_BringsItBackAsANewOneWithItsHistory()
    {
        var deleted = Device("lamp", "Old Name");
        deleted.IsActive = false;
        deleted.DeviceDescription = "Old description";
        deleted.CreatedByUserId = "someone-else";
        deleted.CreatedAt = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        deleted.CurrentStatus = DeviceOperationalStatus.InactiveOrIdle;
        deleted.IsCurrentlyOnline = true;
        deleted.EnergyConsumptionHistory.Add(new DeviceEnergyConsumption { MeasurementTimestamp = DateTime.UtcNow });
        _context.SmartDevices.Add(deleted);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = await _controller.RegisterDeviceAsync(Device("lamp", "New Name"));

        result.Result.Should().BeOfType<CreatedAtActionResult>()
            .Which.Value.Should().BeOfType<SmartHomeDevice>().Which.Id.Should().Be(deleted.Id);
        var stored = await _context.SmartDevices.AsNoTracking().SingleAsync();
        using var all = new AssertionScope();
        stored.Id.Should().Be(deleted.Id);
        stored.IsActive.Should().BeTrue();
        stored.DeviceFriendlyName.Should().Be("New Name");
        stored.DeviceDescription.Should().BeNull();
        stored.CreatedByUserId.Should().Be(CallerId);
        stored.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        stored.UpdatedAt.Should().Be(stored.CreatedAt);
        stored.IsSwitchedOn.Should().BeTrue();
        stored.IsCurrentlyOnline.Should().BeFalse();
        (await _context.EnergyConsumptions.CountAsync(e => e.SmartHomeDeviceId == deleted.Id)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisterDeviceAsync_AnotherRegistrationSavesFirst_ReturnsConflictAndKeepsTheFirst(bool deletedBefore)
    {
        if (deletedBefore)
        {
            await StoreDeletedDeviceAsync("lamp");
        }

        using var context = new SmartHomeDbContext(new DbContextOptionsBuilder<SmartHomeDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new BeforeSaving(() => _controller.RegisterDeviceAsync(Device("lamp", "First"))))
            .Options);

        var result = await CreateController(context).RegisterDeviceAsync(Device("lamp", "Second"));

        result.Result.Should().BeOfType<ConflictObjectResult>();
        var stored = await _context.SmartDevices.AsNoTracking().SingleAsync();
        stored.DeviceFriendlyName.Should().Be("First");
        stored.IsActive.Should().BeTrue();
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisterDeviceAsync_OtherDatabaseError_IsNotReportedAsADuplicate(bool deletedBefore)
    {
        if (deletedBefore)
        {
            await StoreDeletedDeviceAsync("lamp");
        }

        await _context.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER refuse_devices BEFORE INSERT ON SmartDevices BEGIN SELECT RAISE(ABORT, 'refused'); END;
            CREATE TRIGGER refuse_updates BEFORE UPDATE ON SmartDevices BEGIN SELECT RAISE(ABORT, 'refused'); END;
            """);

        var register = () => _controller.RegisterDeviceAsync(Device("lamp", "New Name"));

        await register.Should().ThrowAsync<DbUpdateException>();
    }

    // MQTT topics are case-sensitive, so the device only knows the stored spelling.
    [Fact]
    public async Task IdentifierInAnotherCase_StillMeansTheStoredSpelling()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var context = new CaseInsensitiveContext(
            new DbContextOptionsBuilder<SmartHomeDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();
        var online = Device("Hallway-Lamp", "Online");
        online.IsCurrentlyOnline = true;
        var deleted = Device("Kitchen-Lamp", "Deleted");
        deleted.IsActive = false;
        context.SmartDevices.AddRange(online, deleted);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var mqtt = new Mock<IMqttClientService>();
        var controller = CreateController(context, mqtt);

        var command = await controller.SendCommandAsync("hallway-lamp", new DeviceCommandRequestDto { CommandType = "power_on" });
        var restored = await controller.RegisterDeviceAsync(Device("kitchen-lamp", "Restored"));

        command.Should().BeOfType<AcceptedResult>();
        restored.Result.Should().BeOfType<CreatedAtActionResult>();
        using var all = new AssertionScope();
        mqtt.Invocations.Select(call => call.Arguments[0]).Should().Equal(
            "nexushome/commands/Hallway-Lamp", "nexushome/devices/Kitchen-Lamp/status");
        (await context.SmartDevices.AsNoTracking().Select(d => d.UniqueDeviceIdentifier).ToListAsync())
            .Should().BeEquivalentTo("Hallway-Lamp", "Kitchen-Lamp");
    }

    [Fact]
    public async Task UpdateDeviceAsync_DatabaseError_IsLeftToTheErrorHandler()
    {
        _context.SmartDevices.Add(Device("lamp", "Lamp"));
        await _context.SaveChangesAsync();
        await _context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER refuse_updates BEFORE UPDATE ON SmartDevices BEGIN SELECT RAISE(ABORT, 'refused'); END");

        var update = () => _controller.UpdateDeviceAsync("lamp",
            new DeviceUpdateRequestDto { UniqueDeviceIdentifier = "lamp", DeviceFriendlyName = "New Name" });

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

    private async Task StoreDeletedDeviceAsync(string identifier)
    {
        var device = Device(identifier, "Deleted");
        device.IsActive = false;
        _context.SmartDevices.Add(device);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    // Like SQL Server.
    private sealed class CaseInsensitiveContext(DbContextOptions<SmartHomeDbContext> options) : SmartHomeDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<SmartHomeDevice>().Property(d => d.UniqueDeviceIdentifier).UseCollation("NOCASE");
        }
    }

    private sealed class BeforeSaving(Func<Task> action) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await action();
            return result;
        }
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

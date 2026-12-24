using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Xunit;
using Xunit.Abstractions;
using FluentAssertions;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Comprehensive integration tests for SmartDevicesController
/// Tests complete request-response cycles using WebApplicationFactory
/// Validates API contracts, authentication, validation, and database interactions
/// </summary>
public class SmartDevicesControllerIntegrationTests : IClassFixture<SignedInDevicesApiFactory>, IDisposable
{
    private readonly SignedInDevicesApiFactory _factory;
    private readonly HttpClient _httpClient;
    private readonly ITestOutputHelper _testOutputHelper;
    private readonly IServiceScope _serviceScope;
    private readonly SmartHomeDbContext _databaseContext;

    public SmartDevicesControllerIntegrationTests(
        SignedInDevicesApiFactory factory,
        ITestOutputHelper testOutputHelper)
    {
        _factory = factory;
        _testOutputHelper = testOutputHelper;
        _httpClient = factory.CreateSignedInClient();
        _serviceScope = factory.Services.CreateScope();
        _databaseContext = _serviceScope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();

        // Ensure clean database state for each test
        SeedTestDatabase().GetAwaiter().GetResult();
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task GetAllDevices_WithNoFilters_ShouldReturnPaginatedDeviceList()
    {
        // Arrange
        await SeedMultipleTestDevices();
        var requestUri = "/api/v1/smartdevices?pageSize=10";

        // Act
        var response = await _httpClient.GetAsync(requestUri);
        var responseContent = await response.Content.ReadAsStringAsync();
        var paginatedResult = JsonSerializer.Deserialize<PaginatedResponse<SmartDeviceResponseDto>>(
            responseContent, GetJsonSerializerOptions());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        paginatedResult.Should().NotBeNull();
        paginatedResult!.Items.Should().HaveCountGreaterThan(0);
        paginatedResult.TotalCount.Should().BeGreaterThan(0);
        paginatedResult.PageNumber.Should().Be(1);
        paginatedResult.PageSize.Should().Be(10);

        // Validate response structure
        var firstDevice = paginatedResult.Items.First();
        firstDevice.DeviceIdentifier.Should().NotBeNullOrEmpty();
        firstDevice.FriendlyName.Should().NotBeNullOrEmpty();
        firstDevice.DeviceCategory.Should().NotBeNullOrEmpty();
        firstDevice.ManufacturerName.Should().NotBeNullOrEmpty();

        _testOutputHelper.WriteLine($"Retrieved {paginatedResult.Items.Count} devices out of {paginatedResult.TotalCount} total");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task GetAllDevices_WithCategoryFilter_ShouldReturnFilteredDevices()
    {
        // Arrange
        await SeedMultipleTestDevices();
        var requestUri = "/api/v1/smartdevices?deviceCategory=lighting&pageSize=20";

        // Act
        var response = await _httpClient.GetAsync(requestUri);
        var responseContent = await response.Content.ReadAsStringAsync();
        var paginatedResult = JsonSerializer.Deserialize<PaginatedResponse<SmartDeviceResponseDto>>(
            responseContent, GetJsonSerializerOptions());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        paginatedResult.Should().NotBeNull();
        paginatedResult!.Items.Should().NotBeEmpty()
            .And.OnlyContain(device => device.DeviceCategory == nameof(DeviceCategory.LightingSystem));

        _testOutputHelper.WriteLine($"Filtered results: {paginatedResult.Items.Count} lighting devices found");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task GetDeviceById_WithValidId_ShouldReturnDeviceDetails()
    {
        // Arrange
        var testDevice = await SeedSingleTestDevice();
        var requestUri = $"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}";

        // Act
        var response = await _httpClient.GetAsync(requestUri);
        var responseContent = await response.Content.ReadAsStringAsync();
        var deviceResponse = JsonSerializer.Deserialize<SmartDeviceResponseDto>(
            responseContent, GetJsonSerializerOptions());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        deviceResponse.Should().NotBeNull();
        deviceResponse!.DeviceIdentifier.Should().Be(testDevice.UniqueDeviceIdentifier);
        deviceResponse.FriendlyName.Should().Be(testDevice.DeviceFriendlyName);
        deviceResponse.DeviceCategory.Should().Be(testDevice.DeviceType.ToString());
        deviceResponse.ManufacturerName.Should().Be(testDevice.ManufacturerName);
        deviceResponse.IsOnlineAndReachable.Should().Be(testDevice.IsCurrentlyOnline);

        _testOutputHelper.WriteLine($"Retrieved device: {deviceResponse.FriendlyName} ({deviceResponse.DeviceIdentifier})");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task GetDeviceById_WithInvalidId_ShouldReturnNotFound()
    {
        // Arrange
        var nonExistentDeviceId = "non-existent-device-12345";
        var requestUri = $"/api/v1/smartdevices/{nonExistentDeviceId}";

        // Act
        var response = await _httpClient.GetAsync(requestUri);
        var responseContent = await response.Content.ReadAsStringAsync();

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        responseContent.Should().Contain("Device not found");
        responseContent.Should().Contain(nonExistentDeviceId);

        _testOutputHelper.WriteLine($"Correctly returned 404 for non-existent device: {nonExistentDeviceId}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task RegisterDevice_WithValidData_ShouldCreateDeviceAndReturnCreated()
    {
        // Arrange
        var deviceRequest = CreateValidDeviceRequest("integration-test-device-001");
        var requestUri = "/api/v1/smartdevices";
        var jsonContent = JsonSerializer.Serialize(deviceRequest, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PostAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();
        var createdDevice = JsonSerializer.Deserialize<SmartDeviceResponseDto>(
            responseContent, GetJsonSerializerOptions());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        createdDevice.Should().NotBeNull();
        createdDevice!.DeviceIdentifier.Should().Be(deviceRequest.DeviceIdentifier);
        createdDevice.FriendlyName.Should().Be(deviceRequest.FriendlyName);
        createdDevice.DeviceCategory.Should().Be(nameof(DeviceCategory.LightingSystem));
        createdDevice.ManufacturerName.Should().Be(deviceRequest.ManufacturerName);
        createdDevice.Id.Should().BeGreaterThan(0);
        createdDevice.DeviceRegistrationDate.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));

        // Verify Location header
        response.Headers.Location.Should().NotBeNull();
        response.Headers.Location!.ToString().Should().Contain(deviceRequest.DeviceIdentifier);

        // Verify device was actually saved to database
        var savedDevice = await _databaseContext.SmartDevices
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == deviceRequest.DeviceIdentifier);
        savedDevice.Should().NotBeNull();

        _testOutputHelper.WriteLine($"Successfully created device: {createdDevice.FriendlyName} with ID {createdDevice.Id}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task RegisterDevice_WithDuplicateId_ShouldReturnConflict()
    {
        // Arrange
        var existingDevice = await SeedSingleTestDevice();
        var deviceRequest = CreateValidDeviceRequest(existingDevice.UniqueDeviceIdentifier);
        var requestUri = "/api/v1/smartdevices";
        var jsonContent = JsonSerializer.Serialize(deviceRequest, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PostAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        responseContent.Should().Contain("Device with this identifier already exists");
        responseContent.Should().Contain(existingDevice.UniqueDeviceIdentifier);

        _testOutputHelper.WriteLine($"Correctly rejected duplicate device ID: {existingDevice.UniqueDeviceIdentifier}");
    }

    [Theory]
    [InlineData("", "Device identifier is required")]
    [InlineData("ab", "Device identifier must be between 3 and 100 characters")]
    [InlineData("device with spaces", "Device identifier must start and end with alphanumeric characters")]
    [InlineData("device@invalid", "Device identifier must start and end with alphanumeric characters")]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task RegisterDevice_WithInvalidDeviceId_ShouldReturnBadRequest(string invalidDeviceId, string expectedErrorMessage)
    {
        // Arrange
        var deviceRequest = CreateValidDeviceRequest(invalidDeviceId);
        var requestUri = "/api/v1/smartdevices";
        var jsonContent = JsonSerializer.Serialize(deviceRequest, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PostAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        responseContent.Should().Contain("Validation failed");

        _testOutputHelper.WriteLine($"Validation correctly rejected invalid device ID '{invalidDeviceId}': {expectedErrorMessage}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task UpdateDevice_WithValidData_ShouldUpdateDeviceAndReturnOk()
    {
        // Arrange
        var existingDevice = await SeedSingleTestDevice();
        var updateRequest = CreateValidDeviceRequest(existingDevice.UniqueDeviceIdentifier);
        updateRequest.FriendlyName = "Updated Smart Light Pro Max";
        updateRequest.Description = "Updated device description with new features";
        updateRequest.PhysicalLocation = "Updated Master Bedroom";
        updateRequest.MaximumPowerRatingWatts = 75m;

        var requestUri = $"/api/v1/smartdevices/{existingDevice.UniqueDeviceIdentifier}";
        var jsonContent = JsonSerializer.Serialize(updateRequest, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PutAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();
        var updatedDevice = JsonSerializer.Deserialize<SmartDeviceResponseDto>(
            responseContent, GetJsonSerializerOptions());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        updatedDevice.Should().NotBeNull();
        updatedDevice!.FriendlyName.Should().Be(updateRequest.FriendlyName);
        updatedDevice.Description.Should().Be(updateRequest.Description);
        updatedDevice.PhysicalLocation.Should().Be(updateRequest.PhysicalLocation);
        updatedDevice.MaximumPowerRatingWatts.Should().Be(updateRequest.MaximumPowerRatingWatts);
        updatedDevice.LastUpdatedTimestamp.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));

        // Verify database was actually updated, not only the copy this context already tracks
        var databaseDevice = await _databaseContext.SmartDevices
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == existingDevice.UniqueDeviceIdentifier);
        databaseDevice.Should().NotBeNull();
        databaseDevice!.DeviceFriendlyName.Should().Be(updateRequest.FriendlyName);

        _testOutputHelper.WriteLine($"Successfully updated device: {updatedDevice.FriendlyName}");
    }

    // Clients read a device, change a field and send everything back.
    [Theory]
    [InlineData("maximumPowerRating")]
    [InlineData("maximumPowerRatingWatts")]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task UpdateDevice_WithEitherPowerNameChangedInWhatWasRead_StoresTheChange(string field)
    {
        var uri = $"/api/v1/smartdevices/{(await SeedSingleTestDevice()).UniqueDeviceIdentifier}";
        var device = (await _httpClient.GetFromJsonAsync<JsonObject>(uri))!;
        device[field] = 75;

        var response = await _httpClient.PutAsJsonAsync(uri, device);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await _httpClient.GetFromJsonAsync<JsonElement>(uri);
        updated.GetProperty("maximumPowerRating").GetDecimal().Should().Be(75);
        updated.GetProperty("maximumPowerRatingWatts").GetDecimal().Should().Be(75);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task UpdateDevice_StoredAboveThePowerRange_IsRefusedOnlyIfThePowerChanges()
    {
        var stored = await SeedSingleTestDevice();
        stored.MaximumPowerRating = 250_000;
        await _databaseContext.SaveChangesAsync();
        var uri = $"/api/v1/smartdevices/{stored.UniqueDeviceIdentifier}";
        var device = (await _httpClient.GetFromJsonAsync<JsonObject>(uri))!;

        device["deviceFriendlyName"] = "Renamed";
        var renamed = await _httpClient.PutAsJsonAsync(uri, device);
        device["maximumPowerRating"] = 300_000;
        var stillOutOfRange = await _httpClient.PutAsJsonAsync(uri, device);

        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        stillOutOfRange.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await stillOutOfRange.Content.ReadAsStringAsync()).Should().Contain("MaximumPowerRating");
        var after = await _httpClient.GetFromJsonAsync<JsonElement>(uri);
        after.GetProperty("deviceFriendlyName").GetString().Should().Be("Renamed");
        after.GetProperty("maximumPowerRating").GetDecimal().Should().Be(250_000);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task UpdateDevice_WithNonExistentId_ShouldReturnNotFound()
    {
        // Arrange
        var nonExistentDeviceId = "non-existent-device-update-test";
        var updateRequest = CreateValidDeviceRequest(nonExistentDeviceId);
        var requestUri = $"/api/v1/smartdevices/{nonExistentDeviceId}";
        var jsonContent = JsonSerializer.Serialize(updateRequest, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PutAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        responseContent.Should().Contain("Device not found");
        responseContent.Should().Contain(nonExistentDeviceId);

        _testOutputHelper.WriteLine($"Correctly returned 404 for non-existent device update: {nonExistentDeviceId}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task DeleteDevice_WithOfflineDevice_ShouldDeleteAndReturnNoContent()
    {
        // Arrange
        var testDevice = await SeedSingleTestDevice();
        // Ensure device is offline
        testDevice.IsCurrentlyOnline = false;
        _databaseContext.SmartDevices.Update(testDevice);
        await _databaseContext.SaveChangesAsync();

        var requestUri = $"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}";

        // Act
        var response = await _httpClient.DeleteAsync(requestUri);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify no active device is left; the row stays because its readings belong to it
        var deletedDevice = await _databaseContext.SmartDevices
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == testDevice.UniqueDeviceIdentifier && d.IsActive);
        deletedDevice.Should().BeNull();
        (await _httpClient.GetAsync($"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        _testOutputHelper.WriteLine($"Successfully deleted offline device: {testDevice.DeviceFriendlyName}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task DeleteDevice_WithOnlineDeviceWithoutForce_ShouldReturnConflict()
    {
        // Arrange
        var testDevice = await SeedSingleTestDevice();
        // Ensure device is online
        testDevice.IsCurrentlyOnline = true;
        _databaseContext.SmartDevices.Update(testDevice);
        await _databaseContext.SaveChangesAsync();

        var requestUri = $"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}";

        // Act
        var response = await _httpClient.DeleteAsync(requestUri);
        var responseContent = await response.Content.ReadAsStringAsync();

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        responseContent.Should().Contain("Cannot delete online device");
        responseContent.Should().Contain("forceDelete=true");

        // Verify device was NOT deleted
        var stillExistingDevice = await _databaseContext.SmartDevices
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == testDevice.UniqueDeviceIdentifier);
        stillExistingDevice.Should().NotBeNull();

        _testOutputHelper.WriteLine($"Correctly prevented deletion of online device: {testDevice.DeviceFriendlyName}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task DeleteDevice_WithOnlineDeviceWithForce_ShouldDeleteAndReturnNoContent()
    {
        // Arrange
        var testDevice = await SeedSingleTestDevice();
        // Ensure device is online
        testDevice.IsCurrentlyOnline = true;
        _databaseContext.SmartDevices.Update(testDevice);
        await _databaseContext.SaveChangesAsync();

        var requestUri = $"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}?forceDelete=true";

        // Act
        var response = await _httpClient.DeleteAsync(requestUri);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify no active device is left; the row stays because its readings belong to it
        var deletedDevice = await _databaseContext.SmartDevices
            .FirstOrDefaultAsync(d => d.UniqueDeviceIdentifier == testDevice.UniqueDeviceIdentifier && d.IsActive);
        deletedDevice.Should().BeNull();
        (await _httpClient.GetAsync($"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        _testOutputHelper.WriteLine($"Successfully force-deleted online device: {testDevice.DeviceFriendlyName}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SendDeviceCommand_WithValidCommand_ShouldReturnAccepted()
    {
        // Arrange
        var testDevice = await SeedSingleTestDevice();
        // Ensure device is online
        testDevice.IsCurrentlyOnline = true;
        _databaseContext.SmartDevices.Update(testDevice);
        await _databaseContext.SaveChangesAsync();

        var commandRequest = new DeviceCommandRequestDto
        {
            DeviceIdentifier = testDevice.UniqueDeviceIdentifier,
            CommandType = "power_toggle",
            CommandParameters = new Dictionary<string, object>
            {
                { "transition_time", 1000 },
                { "brightness_level", 75 }
            },
            PriorityLevel = "normal",
            TimeoutSeconds = 30,
            RequireConfirmation = true
        };

        var requestUri = $"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}/commands";
        var jsonContent = JsonSerializer.Serialize(commandRequest, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PostAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();
        var commandResult = JsonSerializer.Deserialize<Dictionary<string, object>>(
            responseContent, GetJsonSerializerOptions());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        commandResult.Should().NotBeNull();
        commandResult!.Should().ContainKey("executionId");
        commandResult.Should().ContainKey("deviceId");
        commandResult.Should().ContainKey("commandType");
        commandResult.Should().ContainKey("status");
        commandResult!["status"].ToString().Should().Be("queued");
        commandResult["deviceId"].ToString().Should().Be(testDevice.UniqueDeviceIdentifier);
        commandResult["commandType"].ToString().Should().Be(commandRequest.CommandType);

        _testOutputHelper.WriteLine($"Successfully queued command {commandRequest.CommandType} for device {testDevice.DeviceFriendlyName}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SendDeviceCommand_WithOfflineDevice_ShouldReturnServiceUnavailable()
    {
        // Arrange
        var testDevice = await SeedSingleTestDevice();
        // Ensure device is offline
        testDevice.IsCurrentlyOnline = false;
        _databaseContext.SmartDevices.Update(testDevice);
        await _databaseContext.SaveChangesAsync();

        var commandRequest = new DeviceCommandRequestDto
        {
            DeviceIdentifier = testDevice.UniqueDeviceIdentifier,
            CommandType = "power_on",
            PriorityLevel = "normal"
        };

        var requestUri = $"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}/commands";
        var jsonContent = JsonSerializer.Serialize(commandRequest, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PostAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        responseContent.Should().Contain("Device is offline or unreachable");
        responseContent.Should().Contain(testDevice.UniqueDeviceIdentifier);

        _testOutputHelper.WriteLine($"Correctly rejected command for offline device: {testDevice.DeviceFriendlyName}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SubmitDeviceTelemetry_WithValidData_ShouldReturnAccepted()
    {
        // Arrange
        var testDevice = await SeedSingleTestDevice();
        var telemetryData = new DeviceTelemetryRequest
        {
            DeviceId = testDevice.UniqueDeviceIdentifier,
            PowerConsumption = 25.75m
        };

        var requestUri = $"/api/v1/smartdevices/{testDevice.UniqueDeviceIdentifier}/telemetry";
        var jsonContent = JsonSerializer.Serialize(telemetryData, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PostAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();
        var processingResult = JsonSerializer.Deserialize<Dictionary<string, object>>(
            responseContent, GetJsonSerializerOptions());

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        processingResult.Should().NotBeNull();
        processingResult!.Should().ContainKey("processingId");
        processingResult.Should().ContainKey("deviceId");
        processingResult.Should().ContainKey("timestamp");
        processingResult.Should().ContainKey("status");
        processingResult!["status"].ToString().Should().Be("processed");
        processingResult["deviceId"].ToString().Should().Be(testDevice.UniqueDeviceIdentifier);

        _testOutputHelper.WriteLine($"Successfully processed telemetry for device {testDevice.DeviceFriendlyName}");
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SubmitDeviceTelemetry_WithNonExistentDevice_ShouldReturnNotFound()
    {
        // Arrange
        var nonExistentDeviceId = "non-existent-telemetry-device";
        var telemetryData = new DeviceTelemetryRequest
        {
            DeviceId = nonExistentDeviceId,
            PowerConsumption = 42m
        };

        var requestUri = $"/api/v1/smartdevices/{nonExistentDeviceId}/telemetry";
        var jsonContent = JsonSerializer.Serialize(telemetryData, GetJsonSerializerOptions());
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        // Act
        var response = await _httpClient.PostAsync(requestUri, httpContent);
        var responseContent = await response.Content.ReadAsStringAsync();

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        responseContent.Should().Contain("Device not found");
        responseContent.Should().Contain(nonExistentDeviceId);

        _testOutputHelper.WriteLine($"Correctly rejected telemetry for non-existent device: {nonExistentDeviceId}");
    }

    // /api/Device/telemetry follows the same rules; TelemetryIntervalTests covers them in full.
    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SubmitDeviceTelemetry_RecordsEnergyOnlyForAMeasuredInterval()
    {
        var id = (await SeedSingleTestDevice()).UniqueDeviceIdentifier;
        var start = DateTime.UtcNow.AddHours(-3);
        Task<HttpResponseMessage> Send(object telemetry) =>
            _httpClient.PostAsJsonAsync($"/api/v1/smartdevices/{id}/telemetry", telemetry);
        object Interval(double hours, int averageWatts) =>
            new { deviceId = id, interval = new { start, end = start.AddHours(hours), averageWatts } };
        async Task<int> CountReadings() =>
            (await _httpClient.GetFromJsonAsync<JsonElement>($"/api/Device/{id}/energy")).GetArrayLength();

        var powerOnly = await Send(new { deviceId = id, powerConsumption = 40 });
        var readingsAfterPower = await CountReadings();
        var interval = await Send(Interval(hours: 1, averageWatts: 500));
        var sameAgain = await Send(Interval(hours: 1, averageWatts: 500));
        var overlapping = await Send(Interval(hours: 2, averageWatts: 500));
        var endsBeforeItStarts = await Send(Interval(hours: -1, averageWatts: 500));
        var otherDevice = await Send(new { deviceId = "another-device", powerConsumption = 99 });

        new[] { powerOnly, interval, sameAgain, overlapping, endsBeforeItStarts, otherDevice }
            .Select(response => response.StatusCode)
            .Should().Equal(HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.Accepted,
                HttpStatusCode.Conflict, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest);
        readingsAfterPower.Should().Be(0);
        (await CountReadings()).Should().Be(1);
        var device = await _httpClient.GetFromJsonAsync<JsonElement>($"/api/v1/smartdevices/{id}");
        device.GetProperty("currentPowerConsumption").GetDecimal().Should().Be(40);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task GetAllDevices_AcrossPages_ReturnsEveryDeviceOnce()
    {
        await SeedMultipleTestDevices();

        var first = await _httpClient.GetFromJsonAsync<PaginatedResponse<SmartDeviceResponseDto>>("/api/v1/smartdevices?pageSize=2");
        var second = await _httpClient.GetFromJsonAsync<PaginatedResponse<SmartDeviceResponseDto>>("/api/v1/smartdevices?pageSize=2&pageNumber=2");

        first!.Items.Concat(second!.Items).Select(device => device.FriendlyName)
            .Should().Equal("Test Security Camera", "Test Smart Bulb 1", "Test Smart Thermostat");
        (first.TotalCount, first.TotalPages, first.HasPreviousPage, first.HasNextPage).Should().Be((3, 2, false, true));
        (second.TotalCount, second.TotalPages, second.HasPreviousPage, second.HasNextPage).Should().Be((3, 2, true, false));
    }

    [Theory]
    [InlineData("pageNumber=0")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("deviceCategory=toaster")]
    [InlineData("deviceCategory=999")]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task GetAllDevices_WithInvalidQuery_ShouldReturnBadRequest(string query)
    {
        var response = await _httpClient.GetAsync($"/api/v1/smartdevices?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("deviceCategory", "toaster")]
    [InlineData("deviceType", 999)]
    [InlineData("maximumPowerRatingWatts", -1)]
    [InlineData("maximumPowerRating", -0.4)]
    [InlineData("maximumPowerRating", 3_000_000_000)]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task RegisterDevice_WithInvalidValue_ShouldReturnBadRequest(string field, object value)
    {
        var device = new Dictionary<string, object>
        {
            ["uniqueDeviceIdentifier"] = "test-invalid-value",
            ["deviceFriendlyName"] = "Hallway lamp",
            ["manufacturerName"] = "Acme",
            [field] = value
        };

        var response = await _httpClient.PostAsJsonAsync("/api/v1/smartdevices", device);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SendDeviceCommand_PublishesItToTheCommandTopicOfTheDevice()
    {
        var device = await SeedSingleTestDevice();

        var response = await SendCommandAsync(device, new
        {
            commandType = "set_brightness",
            commandParameters = new { level = 75 },
            timeoutSeconds = 5
        });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var message = JsonSerializer.Deserialize<JsonElement>(PublishedTo(device).Should().ContainSingle().Subject);
        message.GetProperty("Command").GetString().Should().Be("set_brightness");
        message.GetProperty("Parameters").GetProperty("level").GetInt32().Should().Be(75);
        message.GetProperty("TimeoutSeconds").GetInt32().Should().Be(5);
        message.GetProperty("ExecutionId").GetGuid().Should().Be(result.GetProperty("executionId").GetGuid());
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SendDeviceCommand_WhenTheBrokerIsUnreachable_ShouldReturnServiceUnavailable()
    {
        var device = await SeedSingleTestDevice();
        _factory.Broker
            .Setup(broker => broker.PublishAsync($"nexushome/devices/{device.UniqueDeviceIdentifier}/cmd",
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Not connected"));

        var response = await SendCommandAsync(device, new { commandType = "power_on" });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain("MQTT broker");
    }

    // A request that the API cannot carry out as written must not reach the device.
    [Theory]
    [InlineData("""{ "commandType": "unlock", "schedulingInfo": { "scheduledExecutionTime": "2030-01-01T00:00:00Z" } }""")]
    [InlineData("""{ "commandType": "unlock", "deviceIdentifier": "another-device" }""")]
    [InlineData("""{ "commandType": "unlock", "timeoutSeconds": 0 }""")]
    [InlineData("""{ "commandParameters": {} }""")]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task SendDeviceCommand_ThatCannotBeCarriedOutAsWritten_IsNotSent(string body)
    {
        var device = await SeedSingleTestDevice();

        var response = await SendCommandAsync(device, JsonSerializer.Deserialize<JsonElement>(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        PublishedTo(device).Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Integration")]
    [Trait("Component", "SmartDevicesController")]
    public async Task DeviceThatIsSwitchedOff_CanStillBeReadCommandedAndDeleted()
    {
        var device = await SeedSingleTestDevice();
        var uri = $"/api/v1/smartdevices/{device.UniqueDeviceIdentifier}";
        var oldUri = $"/api/Device/{device.UniqueDeviceIdentifier}";
        (await _httpClient.PostAsync($"{oldUri}/toggle", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var read = await _httpClient.GetAsync(uri);
        var command = await SendCommandAsync(device, new { commandType = "power_on" });
        var delete = await _httpClient.DeleteAsync($"{uri}?forceDelete=true");
        var readAfterDelete = await _httpClient.GetAsync(oldUri);

        read.StatusCode.Should().Be(HttpStatusCode.OK);
        command.StatusCode.Should().Be(HttpStatusCode.Accepted);
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        readAfterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // Helper methods for test setup and data creation
    private Task<HttpResponseMessage> SendCommandAsync(SmartHomeDevice device, object command) =>
        _httpClient.PostAsJsonAsync($"/api/v1/smartdevices/{device.UniqueDeviceIdentifier}/commands", command);

    private List<string> PublishedTo(SmartHomeDevice device) =>
        _factory.Broker.Invocations
            .Where(call => call.Method.Name == nameof(IMqttClientService.PublishAsync)
                && (string)call.Arguments[0]! == $"nexushome/devices/{device.UniqueDeviceIdentifier}/cmd")
            .Select(call => (string)call.Arguments[1]!)
            .ToList();

    private async Task SeedTestDatabase()
    {
        // Ensure database is created and clean
        await _databaseContext.Database.EnsureCreatedAsync();
        
        // Remove existing test data
        var existingDevices = _databaseContext.SmartDevices
            .Where(d => d.UniqueDeviceIdentifier.StartsWith("test-") || 
                       d.UniqueDeviceIdentifier.StartsWith("integration-test-"));
        _databaseContext.SmartDevices.RemoveRange(existingDevices);
        
        await _databaseContext.SaveChangesAsync();
    }

    private async Task<SmartHomeDevice> SeedSingleTestDevice()
    {
        var testDevice = new SmartHomeDevice
        {
            UniqueDeviceIdentifier = $"test-device-{Guid.NewGuid():N}"[..25],
            DeviceFriendlyName = "Test Smart Light",
            DeviceDescription = "Integration test smart light device",
            DeviceType = DeviceCategory.Lighting,
            ManufacturerName = "TestManufacturer",
            ModelNumber = "TM-001",
            FirmwareVersion = "1.2.3",
            CommunicationProtocol = "WiFi",
            PhysicalLocation = "Test Living Room",
            MaximumPowerRatingWatts = 60m,
            CurrentPowerConsumption = 25.5m,
            IsCurrentlyOnline = true,
            CurrentStatus = DeviceOperationalStatus.Normal,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            LastCommunicationTime = DateTime.UtcNow.AddMinutes(-1)
        };

        _databaseContext.SmartDevices.Add(testDevice);
        await _databaseContext.SaveChangesAsync();
        return testDevice;
    }

    private async Task SeedMultipleTestDevices()
    {
        var testDevices = new List<SmartHomeDevice>
        {
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = $"test-light-{Guid.NewGuid():N}"[..20],
                DeviceFriendlyName = "Test Smart Bulb 1",
                DeviceType = DeviceCategory.Lighting,
                ManufacturerName = "Philips",
                ModelNumber = "HUE-001",
                PhysicalLocation = "Living Room",
                MaximumPowerRatingWatts = 9m,
                IsCurrentlyOnline = true,
                CurrentStatus = DeviceOperationalStatus.Normal,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                LastCommunicationTime = DateTime.UtcNow.AddMinutes(-2)
            },
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = $"test-thermostat-{Guid.NewGuid():N}"[..25],
                DeviceFriendlyName = "Test Smart Thermostat",
                DeviceType = DeviceCategory.ClimateControl,
                ManufacturerName = "Nest",
                ModelNumber = "NST-002",
                PhysicalLocation = "Hallway",
                MaximumPowerRatingWatts = 200m,
                IsCurrentlyOnline = true,
                CurrentStatus = DeviceOperationalStatus.Normal,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                LastCommunicationTime = DateTime.UtcNow.AddMinutes(-1)
            },
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = $"test-camera-{Guid.NewGuid():N}"[..20],
                DeviceFriendlyName = "Test Security Camera",
                DeviceType = DeviceCategory.Security,
                ManufacturerName = "Ring",
                ModelNumber = "RNG-CAM-001",
                PhysicalLocation = "Front Door",
                MaximumPowerRatingWatts = 15m,
                IsCurrentlyOnline = false,
                CurrentStatus = DeviceOperationalStatus.Offline,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                LastCommunicationTime = DateTime.UtcNow.AddHours(-2)
            }
        };

        _databaseContext.SmartDevices.AddRange(testDevices);
        await _databaseContext.SaveChangesAsync();
    }

    private static SmartDeviceRequestDto CreateValidDeviceRequest(string deviceIdentifier)
    {
        return new SmartDeviceRequestDto
        {
            DeviceIdentifier = deviceIdentifier,
            FriendlyName = "Integration Test Smart Light",
            Description = "Test smart light device for integration testing",
            DeviceCategory = "lighting",
            ManufacturerName = "TestCorp",
            ModelNumber = "TC-SL-001",
            FirmwareVersion = "2.1.0",
            CommunicationProtocol = "WiFi",
            PhysicalLocation = "Test Bedroom",
            AssignedRoom = "Bedroom",
            MaximumPowerRatingWatts = 60m
        };
    }

    private static JsonSerializerOptions GetJsonSerializerOptions()
    {
        return new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
        _serviceScope?.Dispose();
    }
}

/// <summary>
/// Custom WebApplicationFactory for integration testing
/// Configures test environment with in-memory database and test services
/// </summary>
public class SmartDeviceWebApplicationFactory : WebApplicationFactory<Program>
{
    // Resolved once: options are rebuilt per scope, so generating the name inside
    // the callback would give every request its own empty database.
    private readonly string _databaseName = $"TestDb_{Guid.NewGuid()}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // The host refuses to start outside Development without a real signing
        // key, so supply a test-only one just as a deployment would.
        builder.UseSetting("JwtAuthentication:SecretKey", "integration-test-signing-key-not-used-in-production");
        builder.UseSetting("Database:Provider", "InMemory");
        builder.UseSetting("ConnectionStrings:Redis", string.Empty);

        builder.ConfigureServices(services =>
        {
            // Remove the existing DbContext registration
            var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<SmartHomeDbContext>));
            if (descriptor != null)
            {
                services.Remove(descriptor);
            }

            // Add in-memory database for testing
            services.AddDbContext<SmartHomeDbContext>(options =>
            {
                options.UseInMemoryDatabase(_databaseName);
                options.EnableSensitiveDataLogging();
                options.EnableDetailedErrors();
            });

            // Override logging for testing
            services.AddLogging(builder =>
            {
                builder.ClearProviders();
                builder.AddConsole();
                builder.SetMinimumLevel(LogLevel.Warning); // Reduce log noise in tests
            });

            // Add any test-specific service overrides here
            // For example, mock external services like MQTT client, email service, etc.
        });

        builder.UseEnvironment("Testing");
    }
}

/// <summary>
/// The same host with an administrator who is signed in and an MQTT broker that takes every message
/// </summary>
public sealed class SignedInDevicesApiFactory : SmartDeviceWebApplicationFactory
{
    private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
    private AuthenticationHeaderValue? _authorization;

    public Mock<IMqttClientService> Broker { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Security:UseHttpsRedirection", "false");
        builder.UseSetting("InitialAdmin:Password", _adminPassword);
        builder.ConfigureServices(services => services.AddSingleton(Broker.Object));
    }

    public HttpClient CreateSignedInClient()
    {
        var client = CreateClient();
        _authorization ??= SignInAsync(client).GetAwaiter().GetResult();
        client.DefaultRequestHeaders.Authorization = _authorization;
        return client;
    }

    private async Task<AuthenticationHeaderValue> SignInAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "admin", password = _adminPassword });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }
}

/// <summary>
/// A device as a client sends it. The JSON names are the ones this route already uses
/// </summary>
public class SmartDeviceRequestDto
{
    [JsonPropertyName("uniqueDeviceIdentifier")]
    public string DeviceIdentifier { get; set; } = string.Empty;

    [JsonPropertyName("deviceFriendlyName")]
    public string FriendlyName { get; set; } = string.Empty;

    [JsonPropertyName("deviceDescription")]
    public string? Description { get; set; }

    public string DeviceCategory { get; set; } = string.Empty;
    public string ManufacturerName { get; set; } = string.Empty;
    public string? ModelNumber { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? CommunicationProtocol { get; set; }
    public string? PhysicalLocation { get; set; }

    [JsonPropertyName("roomAssignment")]
    public string? AssignedRoom { get; set; }

    public decimal MaximumPowerRatingWatts { get; set; }
}

/// <summary>
/// A device as a client reads it. The JSON names are the ones this route already uses
/// </summary>
public class SmartDeviceResponseDto : SmartDeviceRequestDto
{
    public int Id { get; set; }

    [JsonPropertyName("isCurrentlyOnline")]
    public bool IsOnlineAndReachable { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime DeviceRegistrationDate { get; set; }

    [JsonPropertyName("updatedAt")]
    public DateTime LastUpdatedTimestamp { get; set; }
}

/// <summary>
/// Response model for paginated API results
/// </summary>
public class PaginatedResponse<T>
{
    public List<T> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int PageNumber { get; set; }
    public int PageSize { get; set; }
    public int TotalPages { get; set; }
    public bool HasPreviousPage { get; set; }
    public bool HasNextPage { get; set; }
}

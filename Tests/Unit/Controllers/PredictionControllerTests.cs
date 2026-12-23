using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NexusHome.IoT.AI;
using NexusHome.IoT.API.Controllers;
using NexusHome.IoT.Core.Domain;
using Xunit;
using ISmartDeviceManager = NexusHome.IoT.Core.Services.Interfaces.ISmartDeviceManager;

namespace NexusHome.IoT.Tests.Unit.Controllers;

[Trait("Category", "Unit")]
public class PredictionControllerTests
{
    [Fact]
    public async Task GetNextAction_WithUnknownDevice_ShouldReturnNotFound()
    {
        // Arrange
        var mockDeviceManager = new Mock<ISmartDeviceManager>();
        mockDeviceManager
        .Setup(m => m.GetDeviceByIdAsync("nao-existe-57"))
        .ReturnsAsync((SmartHomeDevice?)null);
        var mockPredictionService = new Mock<IPredictiveMaintenanceService>();
        var controller = new PredictionController(mockPredictionService.Object, mockDeviceManager.Object);

        // Act
        var result = await controller.GetNextAction("nao-existe-57");

        // Assert
        Assert.IsType<NotFoundResult>(result.Result);
        mockPredictionService.Verify(
        s => s.PredictMaintenanceNeedAsync(It.IsAny<int>()),
        Times.Never());

    }

    [Fact]
    public async Task GetNextAction_WithValidDevice_ShouldUseDatabaseId()
    {
        // Arrange
        var mockDeviceManager = new Mock<ISmartDeviceManager>();
        var mockPredictionService = new Mock<IPredictiveMaintenanceService>();

        var device = new SmartHomeDevice
        {
            Id = 42,
            UniqueDeviceIdentifier = "smart-light-01"
        };

        mockDeviceManager
            .Setup(m => m.GetDeviceByIdAsync("smart-light-01"))
            .ReturnsAsync(device);

        mockPredictionService
            .Setup(s => s.PredictMaintenanceNeedAsync(42))
            .ReturnsAsync(new MaintenancePrediction
            {
                DeviceId = 42,
                FailureProbability = 0.8
            });

        var controller = new PredictionController(
            mockPredictionService.Object,
            mockDeviceManager.Object);

        // Act
        var result = await controller.GetNextAction("smart-light-01");

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result.Result);

        var suggestion = Assert.IsType<ActionSuggestion>(ok.Value);

        Assert.Equal("smart-light-01", suggestion.DeviceId);

        mockPredictionService.Verify(
            s => s.PredictMaintenanceNeedAsync(42),
            Times.Once());

    }

}

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusHome.IoT.Core.Services;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Services;

[Trait("Category", "Unit")]
[Trait("Component", "PredictiveMaintenance")]
public class PredictiveMaintenanceServiceTests
{
    [Fact]
    public async Task PredictMaintenanceNeedAsync_ReturnsAProbabilityForTheDevice()
    {
        var service = new PredictiveMaintenanceService(NullLogger<PredictiveMaintenanceService>.Instance);

        var prediction = await service.PredictMaintenanceNeedAsync(42);

        prediction.DeviceId.Should().Be(42);
        prediction.FailureProbability.Should().BeInRange(0, 1);
    }
}

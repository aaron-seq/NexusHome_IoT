using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Services;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Services;

[Trait("Category", "Unit")]
[Trait("Component", "AutomationRules")]
public sealed class AutomationRuleProcessorServiceTests
{
    /// <summary>A database can also report a timeout as a cancellation.</summary>
    [Theory, InlineData(typeof(InvalidOperationException)), InlineData(typeof(TaskCanceledException))]
    public async Task FailedCheck_DoesNotStopTheWorker(Type exception)
    {
        var engine = new Mock<IAutomationRuleEngine>();
        engine.Setup(rules => rules.EvaluateRulesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(exception)!);
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddScoped(_ => engine.Object)
            .BuildServiceProvider();
        using var worker = ActivatorUtilities.CreateInstance<AutomationRuleProcessorService>(provider);

        await worker.StartAsync(CancellationToken.None);

        engine.Verify(rules => rules.EvaluateRulesAsync(It.IsAny<CancellationToken>()), Times.Once);
        worker.ExecuteTask!.IsCompleted.Should().BeFalse("it waits for the next check");
        await worker.StopAsync(CancellationToken.None);
    }
}

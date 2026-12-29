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
        using var checkStarted = new SemaphoreSlim(0);
        var engine = new Mock<IAutomationRuleEngine>();
        engine.Setup(rules => rules.EvaluateRulesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => checkStarted.Release())
            .ThrowsAsync((Exception)Activator.CreateInstance(exception)!);
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddScoped(_ => engine.Object)
            .BuildServiceProvider();
        using var worker = ActivatorUtilities.CreateInstance<AutomationRuleProcessorService>(provider);

        await worker.StartAsync(CancellationToken.None);

        (await checkStarted.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("the worker checks the rules when it starts");
        await Task.WhenAny(worker.ExecuteTask!, Task.Delay(200));
        worker.ExecuteTask!.IsCompleted.Should().BeFalse("it waits for the next check");
        await worker.StopAsync(CancellationToken.None);
    }
}

using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NexusHome.IoT.Core.DTOs;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Tests.Integration.Controllers;
using Xunit;

namespace NexusHome.IoT.Tests.Integration;

/// <summary>
/// Starts the real host, so these tests cover the shipped configuration keys and
/// service registration as well as the worker.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "EnergyOptimization")]
public sealed class EnergyOptimizationWorkerTests : IClassFixture<SmartDeviceWebApplicationFactory>
{
    private readonly ManualClock _clock = new();
    private readonly SemaphoreSlim _passes = new(0);
    private readonly Mock<IEnergyOptimizationService> _optimizer = new();
    private readonly Mock<ILogger> _logger = new();
    private readonly WebApplicationFactory<Program> _factory;

    public EnergyOptimizationWorkerTests(SmartDeviceWebApplicationFactory factory)
    {
        _optimizer.Setup(o => o.OptimizeEnergyUsageAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>()))
            .Callback(() => _passes.Release())
            .ReturnsAsync(new OptimizationResult { Strategies = [new() { Name = "Shift load", AutoExecute = true }] });

        // The host logs a background service that ends unexpectedly, so record both loggers.
        _logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var loggers = new Mock<ILoggerFactory>();
        loggers.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(NullLogger.Instance);
        loggers.Setup(f => f.CreateLogger(It.Is<string>(category =>
                category == typeof(EnergyOptimizationBackgroundService).FullName
                || category.StartsWith("Microsoft.Extensions.Hosting"))))
            .Returns(_logger.Object);

        _factory = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(loggers.Object);
            services.AddScoped(_ => _optimizer.Object);
        }));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    public async Task Worker_RunsAtTheConfiguredInterval(int minutes)
    {
        using var host = WithSetting("OptimizationIntervalMinutes", minutes.ToString());
        _ = host.Services;
        (await PassRunsWithinAsync(seconds: 10)).Should().BeTrue("the first pass runs at startup");

        _clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
        (await PassRunsWithinAsync(seconds: 0.2)).Should().BeFalse("the interval has not passed yet");

        _clock.Advance(TimeSpan.FromSeconds(1));
        (await PassRunsWithinAsync(seconds: 10)).Should().BeTrue($"{minutes} minutes have passed");
        _optimizer.Verify(
            o => o.ExecuteOptimizationPlanAsync(It.Is<OptimizationPlan>(plan => plan.Name == "Shift load")),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task DisabledWorker_NeitherAnalysesNorDispatches()
    {
        using var host = WithSetting("EnableAutomaticOptimization", "false");
        _ = host.Services;

        _clock.Advance(TimeSpan.FromDays(1));

        (await PassRunsWithinAsync(seconds: 0.2)).Should().BeFalse("the worker is disabled");
        _optimizer.Invocations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1441")]
    [InlineData("soon")]
    public void InvalidInterval_StopsStartupAndNamesTheSetting(string interval)
    {
        using var host = WithSetting("OptimizationIntervalMinutes", interval);

        var start = () => host.Services;

        start.Should().Throw<Exception>().WithMessage("*EnergyOptimization:OptimizationIntervalMinutes*");
    }

    [Fact]
    public async Task StoppingTheHost_EndsTheWorkerWithoutLoggingAFailure()
    {
        var host = WithSetting("EnableAutomaticOptimization", "true");
        var worker = host.Services.GetServices<IHostedService>().OfType<EnergyOptimizationBackgroundService>().Single();
        (await PassRunsWithinAsync(seconds: 10)).Should().BeTrue("the first pass runs at startup");

        await host.DisposeAsync();

        worker.ExecuteTask!.IsCompleted.Should().BeTrue();
        worker.ExecuteTask.IsFaulted.Should().BeFalse();
        var entries = _logger.Invocations.Where(call => call.Method.Name == nameof(ILogger.Log))
            .Select(call => (Level: (LogLevel)call.Arguments[0]!, Message: call.Arguments[2]!.ToString()))
            .ToList();
        entries.Should().Contain(entry => entry.Message == "Hosting stopped", "the host's own log is recorded");
        entries.Should().OnlyContain(entry => entry.Level < LogLevel.Warning);
    }

    private WebApplicationFactory<Program> WithSetting(string name, string value) =>
        _factory.WithWebHostBuilder(builder => builder.UseSetting($"EnergyOptimization:{name}", value));

    private Task<bool> PassRunsWithinAsync(double seconds) => _passes.WaitAsync(TimeSpan.FromSeconds(seconds));

    /// <summary>A clock whose timers fire only when a test moves it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];

        public void Advance(TimeSpan by) => _timers.ForEach(timer => timer.Advance(by));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(() => callback(state), dueTime, period);
            _timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(Action tick, TimeSpan due, TimeSpan period) : ITimer
    {
        private TimeSpan _due = due;
        private TimeSpan _period = period;

        public void Advance(TimeSpan by)
        {
            for (_due -= by; _due <= TimeSpan.Zero && _period > TimeSpan.Zero; _due += _period)
            {
                tick();
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            (_due, _period) = (dueTime, period);
            return true;
        }

        public void Dispose() => _period = TimeSpan.Zero;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Data;

[Trait("Category", "Unit")]
[Trait("Component", "DatabaseSeeder")]
public sealed class DatabaseSeederTests : IDisposable
{
    private readonly SmartHomeDbContext _context = new(
        new DbContextOptionsBuilder<SmartHomeDbContext>()
            .UseInMemoryDatabase($"Seeder_{Guid.NewGuid()}")
            .Options);

    private readonly RecordingLogger _logger = new();

    [Theory]
    [InlineData("Development", true)]
    [InlineData("Staging", false)]
    [InlineData("Production", false)]
    public async Task DemoData_IsSeededOnlyInDevelopment(string environment, bool expected)
    {
        await SeedAsync(environment);

        (await _context.SmartDevices.AnyAsync()).Should().Be(expected);
        (await _context.AutomationRules.AnyAsync()).Should().BeFalse("a rule for a demo device could not run");
        (await _context.EnergyConsumptions.AnyAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task Production_WithInitialAdmin_CreatesOneAdministratorWithoutLoggingThePassword()
    {
        var password = NewPassword();

        await SeedAsync("Production", username: "owner", password: password);

        var user = await _context.Users.SingleAsync();
        user.Username.Should().Be("owner");
        user.Role.Should().Be("Administrator");
        BCrypt.Net.BCrypt.Verify(password, user.PasswordHash).Should().BeTrue();
        _logger.Output.Should().NotContain(password).And.NotContain(user.PasswordHash);
    }

    [Fact]
    public async Task Production_WithoutInitialAdmin_CreatesNoUserAndSaysHowToAddOne()
    {
        await SeedAsync("Production");

        (await _context.Users.AnyAsync()).Should().BeFalse();
        _logger.Output.Should().Contain("InitialAdmin");
    }

    // BCrypt ignores everything after 72 bytes; each "é" takes two.
    [Theory]
    [InlineData(11, 'x')]
    [InlineData(73, 'x')]
    [InlineData(37, 'é')]
    public async Task Production_WithPasswordOfTheWrongLength_CreatesNoUserAndDoesNotLogThePassword(int length, char character)
    {
        var password = new string(character, length);

        await SeedAsync("Production", password: password);

        (await _context.Users.AnyAsync()).Should().BeFalse();
        _logger.Output.Should().Contain("InitialAdmin").And.Contain("72").And.NotContain(password);
    }

    [Fact]
    public async Task InitialAdmin_IsIgnoredOnceAnAdministratorExists()
    {
        await SeedAsync("Production", username: "owner", password: NewPassword());
        var original = await _context.Users.AsNoTracking().SingleAsync();

        await SeedAsync("Production", username: "intruder", password: NewPassword());

        var remaining = await _context.Users.AsNoTracking().SingleAsync();
        remaining.Username.Should().Be("owner");
        remaining.PasswordHash.Should().Be(original.PasswordHash);
    }

    [Fact]
    public async Task Development_WithoutInitialAdmin_CreatesDemoAdminWithoutLoggingThePassword()
    {
        await SeedAsync("Development");

        var user = await _context.Users.SingleAsync();
        user.Username.Should().Be("admin");
        BCrypt.Net.BCrypt.Verify("Admin123!", user.PasswordHash).Should().BeTrue();
        _logger.Output.Should().NotContain("Admin123!");
    }

    private Task SeedAsync(string environment, string? username = null, string? password = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["InitialAdmin:Username"] = username,
                ["InitialAdmin:Password"] = password
            })
            .Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).BuildServiceProvider();
        var host = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == environment);

        return DatabaseSeeder.SeedAsync(_context, services, _logger, host);
    }

    private static string NewPassword() => $"test-{Guid.NewGuid():N}";

    public void Dispose() => _context.Dispose();

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<string> _entries = new();

        public string Output => string.Join('\n', _entries);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _entries.Add(formatter(state, exception));
    }
}

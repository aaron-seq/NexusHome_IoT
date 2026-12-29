using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using MQTTnet;
using MQTTnet.Server;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Browser;

/// <summary>
/// Runs the built API as its own process, with the Development demo data in a new SQLite
/// file, an MQTT broker, and one installed Chrome. A process of its own can be stopped and started again.
/// </summary>
public sealed class WebClientFixture : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nexushome-browser-").FullName;
    private readonly StringBuilder _apiOutput = new();
    private IPlaywright? _playwright;
    private readonly int _brokerPort = FreePort();
    private Process? _api;
    private MqttServer? _broker;

    private string Database => $"Data Source={Path.Combine(_directory, "test.db")};Pooling=False";

    public IBrowser Browser { get; private set; } = null!;

    public string Address { get; } = $"http://127.0.0.1:{FreePort()}";

    /// <summary>Of the demo administrator. The test that changes it also sets it here.</summary>
    public string Password { get; set; } = "Admin123!";

    /// <summary>What the API told devices to do, for example "off" on a topic with the device's identifier.</summary>
    public ConcurrentQueue<(string Topic, string? Command)> Commands { get; } = new();

    public async Task InitializeAsync()
    {
        await StartBrokerAsync();
        await StartApiAsync();
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new() { Channel = "chrome" });
        await OpenFirstPageAsync();
    }

    /// <summary>
    /// The API and the browser are slow at first, and other classes start at the same time. Without this, the
    /// first test pays for that. A request that hangs still fails here, because the client gives up after 20 seconds
    /// and then shows an error in place of the sign-in.
    /// </summary>
    private async Task OpenFirstPageAsync()
    {
        var page = await Browser.NewPageAsync();
        await page.GotoAsync(Address);
        await Assertions.Expect(page.GetByLabel("User name")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        Console.WriteLine("First page: " + await page.EvaluateAsync<string>(
            """
            () => {
                const [session] = performance.getEntriesByType('resource').filter(entry => entry.name.endsWith('/Auth/refresh'));
                return `sign-in after ${Math.round(performance.now())} ms, session request sent at ${Math.round(session.startTime)} ms and answered in ${Math.round(session.duration)} ms`;
            }
            """));
        await page.CloseAsync();
    }

    public async Task DisposeAsync()
    {
        if (Browser != null)
        {
            await Browser.DisposeAsync();
        }

        _playwright?.Dispose();
        await StopApiAsync();
        await StopBrokerAsync();
        Directory.Delete(_directory, recursive: true);
    }

    public async Task StartApiAsync()
    {
        // Tests/bin/<configuration>/<framework>/ and bin/<configuration>/<framework>/ have the same shape.
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var repository = output.Parent!.Parent!.Parent!.Parent!.FullName;
        var assembly = Path.Combine(repository, "bin", output.Parent.Name, output.Name, "NexusHome.IoT.dll");

        _api = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet", [assembly, "--contentRoot", repository])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Environment =
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Development",
                    ["ASPNETCORE_URLS"] = Address,
                    ["Database__Provider"] = "Sqlite",
                    ["ConnectionStrings__DefaultConnection"] = Database,
                    // Every test signs in from the same address.
                    ["RateLimit__AttemptsPerAddress"] = "1000",
                    ["RateLimit__AttemptsPerAccount"] = "1000",
                    ["EnergyPrice__PerKwh"] = "0.30",
                    ["EnergyPrice__Currency"] = "EUR",
                    ["MqttBroker__Host"] = "127.0.0.1",
                    ["MqttBroker__Port"] = $"{_brokerPort}"
                }
            }
        };
        _api.OutputDataReceived += (_, line) => Keep(line.Data);
        _api.ErrorDataReceived += (_, line) => Keep(line.Data);
        _api.Start();
        _api.BeginOutputReadLine();
        _api.BeginErrorReadLine();

        using var client = new HttpClient();
        for (var attempt = 0; attempt < 120 && !_api.HasExited; attempt++)
        {
            try
            {
                if ((await client.GetAsync($"{Address}/health/ready")).IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }

            await Task.Delay(250);
        }

        throw new InvalidOperationException($"The API did not start:\n{_apiOutput}");
    }

    public async Task StopApiAsync()
    {
        if (_api == null)
        {
            return;
        }

        if (!_api.HasExited)
        {
            _api.Kill();
        }

        await _api.WaitForExitAsync();
        _api.Dispose();
        _api = null;
    }

    public async Task StartBrokerAsync()
    {
        _broker = new MqttFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointPort(_brokerPort)
            .Build());
        _broker.InterceptingPublishAsync += published =>
        {
            var message = JsonSerializer.Deserialize<JsonElement>(published.ApplicationMessage.PayloadSegment);
            if (message.TryGetProperty("Command", out var command))
            {
                Commands.Enqueue((published.ApplicationMessage.Topic, command.GetString()));
            }

            return Task.CompletedTask;
        };
        await _broker.StartAsync();
    }

    public async Task StopBrokerAsync()
    {
        if (_broker != null)
        {
            await _broker.StopAsync();
            _broker.Dispose();
            _broker = null;
        }
    }

    /// <summary>The API connects in the background, and tries again only every ten seconds.</summary>
    public async Task WaitUntilTheApiIsAtTheBrokerAsync()
    {
        for (var attempt = 0; (await _broker!.GetClientsAsync()).Count == 0; attempt++)
        {
            attempt.Should().BeLessThan(200, "the API should connect to the broker");
            await Task.Delay(100);
        }
    }

    /// <summary>Calls the API without the web client, to compare what the client shows.</summary>
    public async Task<HttpClient> SignedInHttpClientAsync(string userName = "admin", string? password = null)
    {
        var client = new HttpClient { BaseAddress = new Uri(Address) };
        var response = await client.PostAsJsonAsync("/api/v1/Auth/login", new { username = userName, password = password ?? Password });
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return client;
    }

    /// <summary>Adds an account with the role User.</summary>
    /// <param name="ownPassword">Replaces the temporary one. Without it, the first sign-in is still to come.</param>
    public async Task<string> AddUserAsync(string temporaryPassword, string? ownPassword = null)
    {
        var name = $"maya-{Guid.NewGuid():N}"[..12];
        using var administrator = await SignedInHttpClientAsync();
        (await administrator.PostAsJsonAsync("/api/v1/Accounts", new { username = name, temporaryPassword })).EnsureSuccessStatusCode();
        if (ownPassword != null)
        {
            using var user = await SignedInHttpClientAsync(name, temporaryPassword);
            (await user.PostAsJsonAsync("/api/v1/Auth/change-password", new { currentPassword = temporaryPassword, newPassword = ownPassword }))
                .EnsureSuccessStatusCode();
        }

        return name;
    }

    /// <summary>
    /// Stores an open alert about a device. The API raises one only after minutes of silence, and
    /// the simulated readings of Development keep every demo device from being silent.
    /// </summary>
    /// <param name="ruleMessage">Makes it the alert of a rule instead of one about silence.</param>
    public async Task AddAlertAsync(string deviceName, DateTime? createdAt = null, string? ruleMessage = null)
    {
        await using var context = OpenDatabase();
        var device = await context.SmartDevices.SingleAsync(d => d.DeviceFriendlyName == deviceName);
        var time = createdAt ?? DateTime.UtcNow;
        context.DeviceAlerts.Add(new DeviceAlert
        {
            SmartHomeDeviceId = device.Id,
            AlertType = ruleMessage == null ? "DeviceOffline" : "PowerRule",
            Severity = "Warning",
            Message = ruleMessage ?? $"{deviceName} has not reported since {time:yyyy-MM-dd HH:mm} UTC.",
            CreatedAt = time,
            UpdatedAt = time
        });
        await context.SaveChangesAsync();
    }

    /// <summary>Stores what a device used in the minute that starts then.</summary>
    public async Task AddEnergyAsync(string deviceId, DateTime start, decimal kilowattHours)
    {
        await using var context = OpenDatabase();
        var device = await context.SmartDevices.SingleAsync(d => d.UniqueDeviceIdentifier == deviceId);
        context.EnergyConsumptions.Add(new DeviceEnergyConsumption
        {
            SmartHomeDeviceId = device.Id,
            MeasurementTimestamp = start,
            IntervalEnd = start.AddMinutes(1),
            PowerConsumptionKilowattHours = kilowattHours
        });
        await context.SaveChangesAsync();
    }

    public async Task RemoveAlertsAsync()
    {
        await using var context = OpenDatabase();
        await context.DeviceAlerts.ExecuteDeleteAsync();
    }

    /// <summary>Stores a rule as earlier versions did: as text, which cannot run. The API no longer adds such rules.</summary>
    public async Task AddTextRuleAsync(string name)
    {
        await using var context = OpenDatabase();
        context.AutomationRules.Add(new IntelligentAutomationRule
        {
            Name = name,
            Condition = "Time >= 14:00 AND Time <= 18:00",
            Action = "Optimize Energy"
        });
        await context.SaveChangesAsync();
    }

    public async Task RemoveRulesAsync()
    {
        await using var context = OpenDatabase();
        await context.AutomationRules.ExecuteDeleteAsync();
    }

    private SmartHomeDbContext OpenDatabase() =>
        new SqliteSmartHomeDbContext(new DbContextOptionsBuilder<SqliteSmartHomeDbContext>().UseSqlite(Database).Options);

    private void Keep(string? line)
    {
        lock (_apiOutput)
        {
            _apiOutput.AppendLine(line);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Browser;

/// <summary>
/// Runs the built API as its own process, with the Development demo data in a new SQLite
/// file, and one installed Chrome. A process of its own can be stopped and started again.
/// </summary>
public sealed class WebClientFixture : IAsyncLifetime
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nexushome-browser-").FullName;
    private readonly StringBuilder _apiOutput = new();
    private IPlaywright? _playwright;
    private Process? _api;

    private string Database => $"Data Source={Path.Combine(_directory, "test.db")};Pooling=False";

    public IBrowser Browser { get; private set; } = null!;

    public string Address { get; } = $"http://127.0.0.1:{FreePort()}";

    /// <summary>Of the demo administrator. The test that changes it also sets it here.</summary>
    public string Password { get; set; } = "Admin123!";

    public async Task InitializeAsync()
    {
        await StartApiAsync();
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new() { Channel = "chrome" });
    }

    public async Task DisposeAsync()
    {
        if (Browser != null)
        {
            await Browser.DisposeAsync();
        }

        _playwright?.Dispose();
        await StopApiAsync();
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
                    // Nothing listens on this port, so the tests never reach a real broker.
                    ["MqttBroker__Host"] = "127.0.0.1",
                    ["MqttBroker__Port"] = "1"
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

    /// <summary>Calls the API without the web client, to compare what the client shows.</summary>
    public async Task<HttpClient> SignedInHttpClientAsync()
    {
        var client = new HttpClient { BaseAddress = new Uri(Address) };
        var response = await client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "admin", password = Password });
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return client;
    }

    /// <summary>
    /// Stores an open alert about a device. The API raises one only after minutes of silence, and
    /// the simulated readings of Development keep every demo device from being silent.
    /// </summary>
    public async Task AddAlertAsync(string deviceName, string message)
    {
        await using var context = OpenDatabase();
        var device = await context.SmartDevices.SingleAsync(d => d.DeviceFriendlyName == deviceName);
        context.DeviceAlerts.Add(new DeviceAlert
        {
            SmartHomeDeviceId = device.Id,
            AlertType = "DeviceOffline",
            Severity = "Warning",
            Message = message,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
    }

    public async Task RemoveAlertsAsync()
    {
        await using var context = OpenDatabase();
        await context.DeviceAlerts.ExecuteDeleteAsync();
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

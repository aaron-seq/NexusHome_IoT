using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using NexusHome.IoT.Application.DTOs;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.Services;
using NexusHome.IoT.Core.Services.Interfaces;

namespace NexusHome.IoT.Infrastructure.Services;

/// <summary>
/// Takes in what devices publish on their telemetry and status topics: checks it, saves it, then updates
/// the shadow and tells signed-in clients. docs/ARCHITECTURE.md describes the topics and payloads.
/// </summary>
public sealed class MqttIntakeService : BackgroundService
{
    private const int MaxPayloadBytes = 4096;
    private const string Online = "online";
    private static readonly TimeSpan QuietTime = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Reports wait here and not in the MQTT client, which would keep any number of them.
    private readonly Channel<Report> _received = Channel.CreateBounded<Report>(1000);

    // Separate, so that a Redis or a browser that does not answer holds up no database write.
    private readonly Channel<Report> _saved;

    // 300 at once let a device send what it measured during an outage.
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        deviceId => RateLimitPartition.GetTokenBucketLimiter(deviceId, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = 300,
            TokensPerPeriod = 5,
            ReplenishmentPeriod = TimeSpan.FromSeconds(1)
        }));

    private readonly Dictionary<string, (DateTimeOffset QuietUntil, int Skipped)> _warnings = new();
    private readonly IMqttClientService _mqtt;
    private readonly IServiceProvider _services;
    private readonly IHubContext<SmartDeviceStatusHub> _hub;
    private readonly TimeProvider _clock;
    private readonly ILogger<MqttIntakeService> _logger;

    public MqttIntakeService(
        IMqttClientService mqtt,
        IServiceProvider services,
        IHubContext<SmartDeviceStatusHub> hub,
        TimeProvider clock,
        ILogger<MqttIntakeService> logger)
    {
        _mqtt = mqtt;
        _services = services;
        _hub = hub;
        _clock = clock;
        _logger = logger;
        _saved = Channel.CreateBounded<Report>(
            new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest },
            report => Warn(report.DeviceId, "was saved, but not passed on to clients and the shadow: too many updates are waiting", null));
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Not in ExecuteAsync, which .NET 10 may run only after MqttConnectionService has connected.
        // At every connection, because the broker forgets the subscriptions of a clean session.
        _mqtt.ConnectionEstablished += SubscribeAsync;
        if (_mqtt.IsConnected)
        {
            try
            {
                await SubscribeAsync();
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Devices are not heard over MQTT until the next connection to the broker");
            }
        }

        await base.StartAsync(cancellationToken);
    }

    private async Task SubscribeAsync()
    {
        await _mqtt.SubscribeAsync(DeviceTopics.AllTelemetry, ReceiveAsync);
        await _mqtt.SubscribeAsync(DeviceTopics.AllStatus, ReceiveAsync);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(SaveReportsAsync(), ShareReportsAsync(stoppingToken));

    /// <summary>
    /// Saves what was received, as far as the host allows time for it. MqttConnectionService has
    /// already disconnected, because the host stops its services in reverse order.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _received.Writer.TryComplete();
        await base.StopAsync(cancellationToken);

        var lost = 0;
        while (_received.Reader.TryRead(out _))
        {
            lost++;
        }

        if (lost > 0)
        {
            _logger.LogWarning("{Count} MQTT messages were not saved before the API stopped", lost);
        }
    }

    // Runs in the MQTT client, so it must not wait for anything.
    private Task ReceiveAsync(string topic, ReadOnlyMemory<byte> payload, bool retained)
    {
        var deviceId = topic.Split('/')[2];
        if (deviceId.Length is 0 or > 100 || deviceId.Any(char.IsControl))
        {
            Drop("?", "the identifier in the topic is not usable");
        }
        else if (retained)
        {
            // Kept by the broker, perhaps for months, so it does not show that the device is alive.
            _logger.LogDebug("Ignored a retained message from device {DeviceId}", deviceId);
        }
        else if (payload.Length > MaxPayloadBytes)
        {
            Drop(deviceId, $"it is larger than {MaxPayloadBytes} bytes");
        }
        else if (!_limiter.AttemptAcquire(deviceId).IsAcquired)
        {
            Drop(deviceId, "this device sends too often");
        }
        else if (Read(deviceId, topic.EndsWith("/status", StringComparison.Ordinal), payload.Span, out var report) is { } problem)
        {
            Drop(deviceId, problem);
        }
        else if (!_received.Writer.TryWrite(report))
        {
            Drop(deviceId, "too many messages are waiting for the database");
        }

        return Task.CompletedTask;
    }

    /// <returns>What is wrong with the payload, without quoting it; null if nothing is</returns>
    private string? Read(string deviceId, bool isStatus, ReadOnlySpan<byte> payload, out Report report)
    {
        report = new Report(deviceId, null, Online);
        try
        {
            if (isStatus)
            {
                var state = JsonSerializer.Deserialize<StatusMessage>(payload, Json)?.State?.ToLowerInvariant();
                report = report with { Status = state ?? string.Empty };
                return state is "on" or "off" ? null : "its state is neither on nor off";
            }

            if (JsonSerializer.Deserialize<DeviceTelemetryRequest>(payload, Json) is { } telemetry)
            {
                telemetry.DeviceId = deviceId; // The topic decides, whatever the payload says.
                report = report with { Telemetry = telemetry };
                return FirstProblem(telemetry) ?? FirstProblem(telemetry.Interval);
            }
        }
        catch (JsonException)
        {
            // Its message can quote the payload.
        }

        return "it is not valid JSON of the documented shape";
    }

    // The rules that ASP.NET Core applies to telemetry sent over HTTP.
    private string? FirstProblem(object? part)
    {
        var problems = new List<ValidationResult>();
        return part == null
            || Validator.TryValidateObject(part, new ValidationContext(part, _services, null), problems, validateAllProperties: true)
                ? null
                : problems[0].ErrorMessage;
    }

    private async Task SaveReportsAsync()
    {
        // Ends when StopAsync completes the queue.
        await foreach (var report in _received.Reader.ReadAllAsync())
        {
            try
            {
                await using var scope = _services.CreateAsyncScope();
                var devices = scope.ServiceProvider.GetRequiredService<ISmartDeviceManager>();
                // SQL Server finds it in any case, but commands go to the stored spelling only.
                var device = await devices.GetDeviceByIdAsync(report.DeviceId);
                bool? saved = device?.UniqueDeviceIdentifier != report.DeviceId ? null
                    : report.Telemetry != null ? await devices.SaveTelemetryAsync(report.Telemetry)
                    : await devices.ConfirmStateAsync(device!.Id, report.Status == "on") ? true : null;
                if (saved == true)
                {
                    _saved.Writer.TryWrite(report);
                }
                else
                {
                    Drop(report.DeviceId, saved == null ? "no such device is registered" : "its interval overlaps a different one");
                }
            }
            catch (Exception exception)
            {
                Drop(report.DeviceId, "it could not be saved", exception);
            }
        }
    }

    private async Task ShareReportsAsync(CancellationToken stoppingToken)
    {
        await foreach (var report in _saved.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await Task.WhenAll(
                        _services.GetRequiredService<DeviceShadowService>().UpdateReportedStateAsync(report.DeviceId, Reported(report)),
                        _hub.Clients.All.SendAsync("ReceiveStatusUpdate", report.DeviceId, report.Status, stoppingToken))
                    .WaitAsync(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (Exception exception)
            {
                stoppingToken.ThrowIfCancellationRequested();
                Warn(report.DeviceId, "was saved, but the shadow or a client could not be updated", exception);
            }
        }
    }

    private static Dictionary<string, object> Reported(Report report)
    {
        var reported = new Dictionary<string, object>();
        if (report.Telemetry is not { } telemetry)
        {
            reported["state"] = report.Status;
            return reported;
        }

        foreach (var (name, value) in new[]
                 {
                     ("powerConsumption", telemetry.PowerConsumption),
                     ("voltage", telemetry.Voltage),
                     ("current", telemetry.Current),
                     ("frequency", telemetry.Frequency),
                     ("powerFactor", telemetry.PowerFactor)
                 })
        {
            if (value != null)
            {
                reported[name] = value;
            }
        }

        return reported;
    }

    private void Drop(string deviceId, string reason, Exception? exception = null) =>
        Warn(deviceId, $"was dropped: {reason}", exception);

    /// <summary>Logs each kind of problem at most once a minute, whichever device causes it.</summary>
    private void Warn(string deviceId, string problem, Exception? exception)
    {
        int skipped;
        lock (_warnings)
        {
            var now = _clock.GetUtcNow();
            (var quietUntil, skipped) = _warnings.GetValueOrDefault(problem);
            if (now < quietUntil)
            {
                _warnings[problem] = (quietUntil, skipped + 1);
                return;
            }

            _warnings[problem] = (now + QuietTime, 0);
        }

        _logger.LogWarning(exception, "MQTT message from device {DeviceId} {Problem}", deviceId,
            skipped == 0 ? problem : $"{problem} ({skipped} more since the last line like this)");
    }

    public override void Dispose()
    {
        _limiter.Dispose();
        base.Dispose();
    }

    /// <param name="DeviceId">From the topic</param>
    /// <param name="Telemetry">Null for a status message</param>
    /// <param name="Status">What clients are told: online after telemetry, else the on or off that the device confirmed</param>
    private sealed record Report(string DeviceId, DeviceTelemetryRequest? Telemetry, string Status);

    private sealed record StatusMessage(string? State);
}

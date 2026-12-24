using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace NexusHome.IoT.Core.Services;

/// <summary>
/// Manages the "Shadow State" (Device Twin) for all devices.
/// Kept in Redis so that it survives restarts, or in memory when no Redis is configured.
/// Structure:
/// - Desired: What the user/system wants the device to be.
/// - Reported: What the device actually is.
/// </summary>
public class DeviceShadowService
{
    private const string KeyPrefix = "device:shadow:";
    private readonly ILogger<DeviceShadowService> _logger;
    private readonly IConnectionMultiplexer? _redis;
    private readonly ConcurrentDictionary<(string DeviceId, string Field), string> _memory = new();

    /// <param name="logger">Logs the changes</param>
    /// <param name="redis">Missing when no Redis is configured</param>
    public DeviceShadowService(ILogger<DeviceShadowService> logger, IConnectionMultiplexer? redis = null)
    {
        _logger = logger;
        _redis = redis;
    }

    /// <summary>
    /// Updates the "Reported" state (from the Device). Properties that are not given keep their last value.
    /// </summary>
    public async Task UpdateReportedStateAsync(string deviceId, Dictionary<string, object> properties)
    {
        // Not atomic, which is enough while only the MQTT intake reports, one message after the other.
        var reported = await ReadAsync(deviceId, "reported");
        foreach (var (name, value) in properties)
        {
            reported[name] = value;
        }

        await WriteAsync(deviceId, "reported", JsonSerializer.Serialize(reported));
        await WriteAsync(deviceId, "lastUpdated", DateTime.UtcNow.ToString("o"));

        _logger.LogDebug("Updated shadow reported state for {DeviceId}", deviceId);
    }

    /// <summary>
    /// Updates the "Desired" state (from the UI/Automation).
    /// </summary>
    public async Task UpdateDesiredStateAsync(string deviceId, Dictionary<string, object> properties)
    {
        var json = JsonSerializer.Serialize(properties);
        await WriteAsync(deviceId, "desired", json);

        _logger.LogInformation("Updated shadow desired state for {DeviceId}: {State}", deviceId, json);
    }

    /// <summary>
    /// Gets the full shadow state (Reported + Desired).
    /// </summary>
    public async Task<(Dictionary<string, object> Reported, Dictionary<string, object> Desired)> GetShadowAsync(string deviceId) =>
        (await ReadAsync(deviceId, "reported"), await ReadAsync(deviceId, "desired"));

    private async Task<Dictionary<string, object>> ReadAsync(string deviceId, string field)
    {
        string? json = _redis == null
            ? _memory.GetValueOrDefault((deviceId, field))
            : await _redis.GetDatabase().HashGetAsync(KeyPrefix + deviceId, field);
        return json == null ? new() : JsonSerializer.Deserialize<Dictionary<string, object>>(json) ?? new();
    }

    private async Task WriteAsync(string deviceId, string field, string value)
    {
        if (_redis == null)
        {
            _memory[(deviceId, field)] = value;
            return;
        }

        await _redis.GetDatabase().HashSetAsync(KeyPrefix + deviceId, field, value);
    }
}

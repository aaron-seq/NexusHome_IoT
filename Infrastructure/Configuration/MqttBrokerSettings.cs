using System.ComponentModel.DataAnnotations;

namespace NexusHome.IoT.Infrastructure.Configuration;

/// <summary>
/// Configuration settings for MQTT broker connection and communication
/// Provides comprehensive options for connecting to local or cloud-based MQTT brokers
/// </summary>
public class MqttBrokerSettings
{
    /// <summary>
    /// MQTT broker hostname or IP address
    /// </summary>
    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string Host { get; set; } = "localhost";

    /// <summary>
    /// MQTT broker port number (standard: 1883 for non-TLS, 8883 for TLS)
    /// </summary>
    [Range(1, 65535)]
    public int Port { get; set; } = 1883;

    /// <summary>
    /// Username for MQTT broker authentication (optional)
    /// </summary>
    [StringLength(100)]
    public string? Username { get; set; }

    /// <summary>
    /// Password for MQTT broker authentication (optional)
    /// </summary>
    [StringLength(255)]
    public string? Password { get; set; }

    /// <summary>
    /// Start of the client identifier. Each start of the API adds random characters, unless CleanSession is false
    /// </summary>
    [Required]
    [StringLength(100, MinimumLength = 1)]
    public string ClientId { get; set; } = "NexusHome-IoT-Platform";

    /// <summary>
    /// Keep-alive period in seconds for MQTT connection health monitoring
    /// </summary>
    [Range(10, 3600)]
    public int KeepAlivePeriod { get; set; } = 60;

    /// <summary>
    /// Whether to start with a clean session (no persistent subscriptions)
    /// </summary>
    public bool CleanSession { get; set; } = true;

    /// <summary>
    /// Whether to use TLS/SSL encryption for MQTT connection
    /// </summary>
    public bool UseTls { get; set; } = false;

    /// <summary>
    /// Connection timeout in seconds
    /// </summary>
    [Range(5, 300)]
    public int ConnectionTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Maximum number of message retries for QoS 1 and 2 messages
    /// </summary>
    [Range(1, 10)]
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>
    /// Delay between reconnection attempts in seconds
    /// </summary>
    [Range(1, 300)]
    public int ReconnectDelaySeconds { get; set; } = 10;

    /// <summary>
    /// Whether to enable automatic reconnection on connection loss
    /// </summary>
    public bool EnableAutoReconnect { get; set; } = true;

    /// <summary>
    /// Maximum number of pending messages to queue when disconnected
    /// </summary>
    [Range(100, 50000)]
    public int MaxPendingMessages { get; set; } = 10000;

    /// <summary>
    /// Whether to log detailed MQTT protocol messages for debugging
    /// </summary>
    public bool EnableDetailedLogging { get; set; } = false;
}

using System.Threading;
using System.Threading.Tasks;

namespace NexusHome.IoT.Core.Services.Interfaces;

/// <summary>
/// Provides comprehensive MQTT messaging capabilities for IoT device communication
/// Supports publish/subscribe patterns, connection management, and message persistence
/// </summary>
public interface IMqttClientService
{
    /// <summary>
    /// Establishes connection to the MQTT broker with authentication and keep-alive settings
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for connection timeout</param>
    /// <returns>True if connection established successfully, false otherwise</returns>
    Task<bool> ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gracefully disconnects from MQTT broker, ensuring all pending messages are delivered
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for disconnect timeout</param>
    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes a message to the specified MQTT topic and waits a few seconds for the broker to acknowledge it
    /// </summary>
    /// <remarks>
    /// Throws without a connection or an acknowledgement. Nothing is queued to be sent later, but a
    /// message that was not acknowledged may still have arrived.
    /// </remarks>
    /// <param name="topicName">MQTT topic path for message routing</param>
    /// <param name="messagePayload">JSON or plain text message content</param>
    /// <param name="qualityOfService">Message delivery guarantee level (0=At most once, 1=At least once, 2=Exactly once)</param>
    /// <param name="retainMessage">Whether broker should retain message for new subscribers</param>
    /// <param name="cancellationToken">Cancellation token for publish timeout</param>
    Task PublishAsync(string topicName, string messagePayload, int qualityOfService = 1, 
                     bool retainMessage = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes to MQTT topic with callback handler for incoming messages
    /// </summary>
    /// <param name="topicPattern">MQTT topic pattern supporting wildcards (+ for single level, # for multi-level)</param>
    /// <param name="messageHandler">
    /// Gets the topic, the payload and whether the message was retained, which means that the broker
    /// kept it from before the subscription. The next message waits until this returns.
    /// </param>
    /// <param name="qualityOfService">Subscription quality of service level</param>
    /// <param name="cancellationToken">Cancellation token for subscription timeout</param>
    Task SubscribeAsync(string topicPattern, Func<string, ReadOnlyMemory<byte>, bool, Task> messageHandler, 
                       int qualityOfService = 1, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unsubscribes from previously subscribed MQTT topic pattern
    /// </summary>
    /// <param name="topicPattern">MQTT topic pattern to unsubscribe from</param>
    /// <param name="cancellationToken">Cancellation token for unsubscribe timeout</param>
    Task UnsubscribeAsync(string topicPattern, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks current connection status to MQTT broker
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Gets the unique client identifier used for MQTT connection
    /// </summary>
    string ClientIdentifier { get; }

    /// <summary>
    /// Event triggered when connection to MQTT broker is established
    /// </summary>
    event Func<Task> ConnectionEstablished;

    /// <summary>
    /// Event triggered when connection to MQTT broker is lost
    /// </summary>
    event Func<Task> ConnectionLost;
}

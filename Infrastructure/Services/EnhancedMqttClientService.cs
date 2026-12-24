using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Extensions.ManagedClient;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Configuration;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NexusHome.IoT.Infrastructure.Services;

/// <summary>
/// Enhanced MQTT client service providing reliable IoT device communication
/// Features connection management, message persistence, automatic reconnection, and structured topic handling
/// </summary>
public class EnhancedMqttClientService : IMqttClientService, IDisposable
{
    // A healthy broker answers within milliseconds.
    private static readonly TimeSpan AcknowledgementTimeout = TimeSpan.FromSeconds(5);

    // The limit in Configuration/mosquitto.conf. Mosquitto confirms a larger message, but discards it.
    private const int MaxPayloadBytes = 65536;

    private readonly ILogger<EnhancedMqttClientService> _logger;
    private readonly MqttBrokerSettings _mqttConfiguration;
    private readonly IManagedMqttClient _managedMqttClient;
    private readonly ConcurrentDictionary<string, Func<string, ReadOnlyMemory<byte>, bool, Task>> _subscriptionHandlers;
    private readonly SemaphoreSlim _connectionSemaphore;
    private bool _isDisposed;

    public EnhancedMqttClientService(
        ILogger<EnhancedMqttClientService> logger,
        IOptions<MqttBrokerSettings> mqttConfiguration)
    {
        ArgumentNullException.ThrowIfNull(mqttConfiguration);

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _mqttConfiguration = mqttConfiguration.Value ?? throw new ArgumentNullException(nameof(mqttConfiguration));
        _subscriptionHandlers = new ConcurrentDictionary<string, Func<string, ReadOnlyMemory<byte>, bool, Task>>();
        _connectionSemaphore = new SemaphoreSlim(1, 1);

        // A broker allows one connection per ID and ends the older one. Only a session that it keeps
        // needs the same ID at the next start.
        ClientIdentifier = _mqttConfiguration.ClientId ?? "NexusHome-IoT-Platform";
        if (_mqttConfiguration.CleanSession)
        {
            ClientIdentifier += "-" + RandomNumberGenerator.GetHexString(16, lowercase: true);
        }
        
        var mqttFactory = new MqttFactory();
        _managedMqttClient = mqttFactory.CreateManagedMqttClient();
        
        ConfigureEventHandlers();
    }

    /// <summary>
    /// Current connection status to MQTT broker
    /// </summary>
    public bool IsConnected => _managedMqttClient?.IsConnected ?? false;

    /// <summary>
    /// Unique client identifier for MQTT connection tracking
    /// </summary>
    public string ClientIdentifier { get; }

    /// <summary>
    /// Event triggered when MQTT broker connection is established
    /// </summary>
    public event Func<Task>? ConnectionEstablished;

    /// <summary>
    /// Event triggered when MQTT broker connection is lost
    /// </summary>
    public event Func<Task>? ConnectionLost;

    /// <summary>
    /// Establishes managed connection to MQTT broker with automatic reconnection
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for connection timeout</param>
    /// <returns>True if connection established successfully</returns>
    public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _connectionSemaphore.WaitAsync(cancellationToken);
        
        try
        {
            if (IsConnected)
            {
                _logger.LogInformation("MQTT client already connected to broker at {BrokerHost}:{BrokerPort}", 
                    _mqttConfiguration.Host, _mqttConfiguration.Port);
                return true;
            }

            var clientOptions = BuildClientOptions();
            var managedOptions = BuildManagedClientOptions(clientOptions);

            _logger.LogInformation("Attempting to connect to MQTT broker at {BrokerHost}:{BrokerPort} with client ID {ClientId}",
                _mqttConfiguration.Host, _mqttConfiguration.Port, ClientIdentifier);

            await _managedMqttClient.StartAsync(managedOptions);

            // Wait for connection with timeout
            var connectionTimeout = TimeSpan.FromSeconds(30);
            var startTime = DateTime.UtcNow;
            
            while (!IsConnected && DateTime.UtcNow - startTime < connectionTimeout)
            {
                await Task.Delay(100, cancellationToken);
                
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("MQTT connection attempt was cancelled");
                }
            }

            if (IsConnected)
            {
                _logger.LogInformation("Successfully connected to MQTT broker with client ID {ClientId}", ClientIdentifier);
                return true;
            }
            else
            {
                _logger.LogError("Failed to establish MQTT connection within timeout period of {TimeoutSeconds} seconds", 
                    connectionTimeout.TotalSeconds);
                return false;
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error occurred while connecting to MQTT broker at {BrokerHost}:{BrokerPort}", 
                _mqttConfiguration.Host, _mqttConfiguration.Port);
            return false;
        }
        finally
        {
            _connectionSemaphore.Release();
        }
    }

    /// <summary>
    /// Gracefully disconnects from MQTT broker, ensuring message delivery
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for disconnect timeout</param>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _connectionSemaphore.WaitAsync(cancellationToken);
        
        try
        {
            if (!IsConnected)
            {
                _logger.LogInformation("MQTT client is already disconnected");
                return;
            }

            _logger.LogInformation("Disconnecting from MQTT broker with client ID {ClientId}", ClientIdentifier);
            
            await _managedMqttClient.StopAsync();
            _subscriptionHandlers.Clear();
            
            _logger.LogInformation("Successfully disconnected from MQTT broker");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error occurred while disconnecting from MQTT broker");
        }
        finally
        {
            _connectionSemaphore.Release();
        }
    }

    /// <summary>
    /// Publishes message to MQTT topic and waits a few seconds for the broker to acknowledge it
    /// </summary>
    /// <param name="topicName">Target MQTT topic path</param>
    /// <param name="messagePayload">Message content (JSON or plain text)</param>
    /// <param name="qualityOfService">QoS level (0=At most once, 1=At least once, 2=Exactly once)</param>
    /// <param name="retainMessage">Whether broker should retain message</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task PublishAsync(string topicName, string messagePayload, int qualityOfService = 1, 
                                  bool retainMessage = false, CancellationToken cancellationToken = default)
    {
        // Argument validation precedes the state check so a caller passing a
        // bad topic gets that error rather than a misleading "not connected".
        ValidateTopicName(topicName);

        if (string.IsNullOrWhiteSpace(messagePayload))
        {
            throw new ArgumentException("Message payload cannot be null or empty", nameof(messagePayload));
        }

        var payload = Encoding.UTF8.GetBytes(messagePayload);
        if (payload.Length > MaxPayloadBytes)
        {
            throw new ArgumentException($"Message payload cannot be larger than {MaxPayloadBytes} bytes", nameof(messagePayload));
        }

        ValidateConnectionState();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AcknowledgementTimeout);

        try
        {
            var innerMessage = new MqttApplicationMessageBuilder()
                .WithTopic(topicName)
                .WithPayload(payload)
                .WithQualityOfServiceLevel((MQTTnet.Protocol.MqttQualityOfServiceLevel)qualityOfService)
                .WithRetainFlag(retainMessage)
                .Build();

            // Not EnqueueAsync: it only queues, and a command that leaves once the broker is back
            // would switch a device when nobody expects it.
            var result = await _managedMqttClient.InternalClient.PublishAsync(innerMessage, timeout.Token);
            if (!result.IsSuccess)
            {
                throw new InvalidOperationException($"The MQTT broker refused the message: {result.ReasonCode}");
            }
            
            _logger.LogDebug("Published message to topic {TopicName} with QoS {QualityOfService}, payload length: {PayloadLength} bytes",
                topicName, qualityOfService, payload.Length);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to publish message to topic {TopicName}", topicName);
            throw;
        }
    }

    /// <summary>
    /// Subscribes to MQTT topic pattern with message handler callback and logs what the broker answers
    /// </summary>
    /// <remarks>Lasts for this connection only. Subscribe again at <see cref="ConnectionEstablished"/>.</remarks>
    /// <param name="topicPattern">MQTT topic pattern with wildcard support</param>
    /// <param name="messageHandler">Gets the topic, the payload and whether the message was retained</param>
    /// <param name="qualityOfService">Subscription QoS level</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task SubscribeAsync(string topicPattern, Func<string, ReadOnlyMemory<byte>, bool, Task> messageHandler, 
                                    int qualityOfService = 1, CancellationToken cancellationToken = default)
    {
        ValidateTopicName(topicPattern);

        if (messageHandler == null)
        {
            throw new ArgumentNullException(nameof(messageHandler));
        }

        ValidateConnectionState();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AcknowledgementTimeout);

        try
        {
            // Store message handler for this topic pattern
            _subscriptionHandlers.AddOrUpdate(topicPattern, messageHandler, (key, existingHandler) => messageHandler);

            var topicFilter = new MqttTopicFilterBuilder()
                .WithTopic(topicPattern)
                .WithQualityOfServiceLevel((MQTTnet.Protocol.MqttQualityOfServiceLevel)qualityOfService)
                .Build();

            // Not the managed client, which only queues it and keeps the answer to itself.
            var result = await _managedMqttClient.InternalClient.SubscribeAsync(topicFilter, timeout.Token);
            foreach (var answer in result.Items)
            {
                if (answer.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2)
                {
                    _logger.LogWarning("The MQTT broker refused the subscription to {TopicPattern}: {ResultCode}. Check the rights of the API's login",
                        topicPattern, answer.ResultCode);
                }
                else
                {
                    _logger.LogInformation("The MQTT broker accepted the subscription to {TopicPattern}: {ResultCode}",
                        topicPattern, answer.ResultCode);
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to subscribe to topic pattern {TopicPattern}", topicPattern);
            throw;
        }
    }

    /// <summary>
    /// Unsubscribes from previously subscribed MQTT topic pattern
    /// </summary>
    /// <param name="topicPattern">Topic pattern to unsubscribe from</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task UnsubscribeAsync(string topicPattern, CancellationToken cancellationToken = default)
    {
        ValidateTopicName(topicPattern);
        
        try
        {
            await _managedMqttClient.UnsubscribeAsync(topicPattern);
            _subscriptionHandlers.TryRemove(topicPattern, out _);
            
            _logger.LogInformation("Successfully unsubscribed from topic pattern {TopicPattern}", topicPattern);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to unsubscribe from topic pattern {TopicPattern}", topicPattern);
            throw;
        }
    }

    private MqttClientOptions BuildClientOptions()
    {
        var clientOptionsBuilder = new MqttClientOptionsBuilder()
            .WithClientId(ClientIdentifier)
            .WithTcpServer(_mqttConfiguration.Host, _mqttConfiguration.Port)
            .WithCleanSession(_mqttConfiguration.CleanSession)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(_mqttConfiguration.KeepAlivePeriod))
            .WithTimeout(TimeSpan.FromSeconds(30));

        // Add authentication if configured
        if (!string.IsNullOrEmpty(_mqttConfiguration.Username))
        {
            clientOptionsBuilder.WithCredentials(_mqttConfiguration.Username, _mqttConfiguration.Password);
        }

        if (_mqttConfiguration.UseTls)
        {
            // NoCheck is the .NET default. Private certificate authorities rarely
            // publish revocation lists, and requiring one rejects their certificates.
            clientOptionsBuilder.WithTlsOptions(tls => tls.UseTls().WithRevocationMode(X509RevocationMode.NoCheck));
        }

        return clientOptionsBuilder.Build();
    }

    private ManagedMqttClientOptions BuildManagedClientOptions(MqttClientOptions clientOptions)
    {
        return new ManagedMqttClientOptionsBuilder()
            .WithClientOptions(clientOptions)
            .WithAutoReconnectDelay(TimeSpan.FromSeconds(10))
            .Build();
    }

    private void ConfigureEventHandlers()
    {
        _managedMqttClient.ConnectedAsync += OnConnectedAsync;
        _managedMqttClient.DisconnectedAsync += OnDisconnectedAsync;
        _managedMqttClient.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;
        _managedMqttClient.ConnectingFailedAsync += OnConnectingFailedAsync;
    }

    private async Task OnConnectedAsync(MqttClientConnectedEventArgs eventArgs)
    {
        _logger.LogInformation("MQTT client successfully connected to broker. Result code: {ResultCode}", 
            eventArgs.ConnectResult?.ResultCode);
        
        if (ConnectionEstablished != null)
        {
            await ConnectionEstablished.Invoke();
        }
    }

    private async Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs eventArgs)
    {
        _logger.LogWarning("MQTT client disconnected from broker. Reason: {Reason}, Exception: {Exception}", 
            eventArgs.Reason, eventArgs.Exception?.Message);
        
        if (ConnectionLost != null)
        {
            await ConnectionLost.Invoke();
        }
    }

    private async Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs eventArgs)
    {
        try
        {
            var topic = eventArgs.ApplicationMessage.Topic;
            ReadOnlyMemory<byte> payload = eventArgs.ApplicationMessage.PayloadSegment;
            
            _logger.LogDebug("Received MQTT message on topic {Topic}, payload length: {PayloadLength} bytes", 
                topic, payload.Length);

            // Find matching subscription handlers
            foreach (var subscription in _subscriptionHandlers)
            {
                if (DoesTopicMatchPattern(topic, subscription.Key))
                {
                    try
                    {
                        await subscription.Value(topic, payload, eventArgs.ApplicationMessage.Retain);
                    }
                    catch (Exception handlerException)
                    {
                        _logger.LogError(handlerException, "Error in message handler for topic pattern {TopicPattern}", 
                            subscription.Key);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error processing received MQTT message");
        }
    }

    private Task OnConnectingFailedAsync(ConnectingFailedEventArgs eventArgs)
    {
        _logger.LogError(eventArgs.Exception, "MQTT client failed to connect to broker");
        return Task.CompletedTask;
    }

    private static bool DoesTopicMatchPattern(string topic, string pattern)
    {
        // Simple topic pattern matching implementation
        // Supports + for single level wildcard and # for multi-level wildcard
        if (pattern.Contains('#'))
        {
            var prefixPattern = pattern.Substring(0, pattern.IndexOf('#'));
            return topic.StartsWith(prefixPattern);
        }
        
        if (pattern.Contains('+'))
        {
            var patternParts = pattern.Split('/');
            var topicParts = topic.Split('/');
            
            if (patternParts.Length != topicParts.Length)
            {
                return false;
            }
            
            for (int i = 0; i < patternParts.Length; i++)
            {
                if (patternParts[i] != "+" && patternParts[i] != topicParts[i])
                {
                    return false;
                }
            }
            
            return true;
        }
        
        return topic == pattern;
    }

    private void ValidateConnectionState()
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("MQTT client is not connected to broker. Call ConnectAsync() first.");
        }
    }

    private static void ValidateTopicName(string topicName)
    {
        // Whitespace-only topics are accepted by the broker but are never what
        // the caller intended, so reject them alongside null and empty.
        if (string.IsNullOrWhiteSpace(topicName))
        {
            throw new ArgumentException("Topic name cannot be null or empty", nameof(topicName));
        }

        if (topicName.Contains("\0"))
        {
            throw new ArgumentException("Topic name cannot contain null characters", nameof(topicName));
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        try
        {
            _managedMqttClient?.StopAsync().GetAwaiter().GetResult();
            _managedMqttClient?.Dispose();
            // The semaphore is left alone: it holds nothing that needs disposing, and
            // DisconnectAsync may still be using it while the host shuts down.
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Error occurred during MQTT client disposal");
        }
        finally
        {
            _isDisposed = true;
        }
    }
}

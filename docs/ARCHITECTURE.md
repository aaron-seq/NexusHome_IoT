# Architecture

## Current structure

[NexusHome.IoT.csproj](../NexusHome.IoT.csproj) builds one ASP.NET Core assembly. Core, Application, Infrastructure, and API are folders in that assembly; the code has direct EF/ASP.NET dependencies across these folders. [ADR-001](adr/ADR-001-clean-architecture.md) records the intended layering, not enforced assembly boundaries.

| Area | Responsibility and entry points |
| --- | --- |
| API | [Program.cs](../Program.cs) wires DI, JWT policies, CORS, middleware, controllers, hubs, and hosted services. Controllers exist in both `API/Controllers/` and `Controllers/`. |
| Application | [DTOs](../Application/DTOs) and [device status hub](../Application/Hubs/SmartDeviceStatusHub.cs). |
| Core | [Domain entities](../Core/Domain), [services and interfaces](../Core/Services) for automation, energy, shadows, security, and maintenance. |
| Infrastructure | [SmartHomeDbContext](../Infrastructure/Data/SmartHomeDbContext.cs), MQTT/weather/utility services, Matter clusters, and device adapters. |
| Client | [NexusHome.Web](../NexusHome.Web/NexusHome.Web.csproj) is a separate Blazor WebAssembly app, outside the API/test solution and CI. |
| Tests | [Tests](../Tests/NexusHome.IoT.Tests.csproj) contains unit tests and HTTP integration fixtures. |

`NexusHome.WebApp` and `NexusHome.DeviceSimulator` contain source fragments without project files and are excluded from the API project. Preserve them until their owners decide whether to integrate or retire them ([#39](https://github.com/aaron-seq/NexusHome_IoT/issues/39)).

## HTTP and real-time contracts

Consult development Swagger and controller attributes for exact models and operations. The API currently has two route families:

| Controller | Base route |
| --- | --- |
| [AuthController](../API/Controllers/AuthController.cs) | `/api/v1/Auth` (`POST login`) |
| [SmartDevicesController](../API/Controllers/SmartDevicesController.cs) | `/api/v1/SmartDevices` |
| [DeviceController](../Controllers/DeviceController.cs) | `/api/Device` |
| [EnergyController](../Controllers/EnergyController.cs) | `/api/Energy` |
| [AutomationController](../Controllers/AutomationController.cs) | `/api/Automation` |
| [PredictionController](../API/Controllers/PredictionController.cs) | `/api/Prediction` |

Every controller and hub requires `UserAccess`; only login, the health probes and, in Development, Swagger are anonymous. Login verifies BCrypt passwords; token/session limitations remain. [Program.cs](../Program.cs) maps `/hubs/deviceStatus`, `/hubs/energy`, and `/hubs/notifications`. Without Redis, SignalR remains local and device shadows are kept in memory, so they are lost when the API stops. It also maps `/hubs/maintenance`, `/health/live` (independent of external services), and `/health/ready` (database check); see [setup details](../SETUP.md).

## Device and background work

Toggling a device looks like this. The API reports whether the command was sent, not whether the device acted on it.

```mermaid
sequenceDiagram
    participant C as Client
    participant A as SmartDevicesController
    participant M as SmartDeviceManager
    participant B as MQTT broker
    C->>A: POST /api/v1/SmartDevices/{id}/toggle
    A->>M: ToggleDeviceAsync
    alt Broker connected
        M->>B: nexushome/devices/{id}/cmd
        A-->>C: 202 Accepted
    else No broker
        A-->>C: 503, nothing sent or queued
    end
```

[SmartDeviceManager](../Infrastructure/Services/SmartDeviceManager.cs) uses the EF context and the MQTT client directly; it does not go through the protocol bridges. [MqttIntakeService](../Infrastructure/Services/MqttIntakeService.cs) takes in what devices publish. [UnifiedProtocolBridge](../Infrastructure/Services/UnifiedProtocolBridge.cs) selects adapters using protocol/device mappings; [UniversalDeviceBridge](../Core/Services/UniversalDeviceBridge.cs) separately updates desired shadow state and uses device-ID prefixes to choose an adapter. Both are registered, but no controller or worker calls either. Their overlapping responsibilities need consumer/behavior evidence before consolidation.

[ADR-002](adr/ADR-002-mqtt-protocol.md) records the MQTT choice and trade-offs. [EnhancedMqttClientService](../Infrastructure/Services/EnhancedMqttClientService.cs) implements the client, [MqttConnectionService](../Infrastructure/Services/MqttConnectionService.cs) owns startup connection work, and [DeviceTopics](../Core/Services/DeviceTopics.cs) builds the topics. Matter handlers and adapters are implementation scaffolding, not certification or evidence of hardware interoperability.

### MQTT topics

There is one scheme, `nexushome/devices/{id}/{telemetry|status|cmd}`, where `{id}` is the device's identifier in the API, in the same upper and lower case. Nobody publishes on a topic that they read.

| Topic | Published by | Payload |
| --- | --- | --- |
| `nexushome/devices/{id}/telemetry` | Device | `{"powerConsumption": 42.5}`, `{"interval": {"start": "2026-01-01T10:00:00Z", "end": "2026-01-01T10:15:00Z", "averageWatts": 40}}`, or both |
| `nexushome/devices/{id}/status` | Device | `{"state": "on"}` or `{"state": "off"}`, which replaces the state the API assumed after its last command |
| `nexushome/devices/{id}/cmd` | API, not retained | `{"Command": "on", "Timestamp": "..."}`; commands sent through the API also have `ExecutionId`, `Parameters`, `Priority`, `TimeoutSeconds` and `RequireConfirmation` |

The API publishes and subscribes with QoS 1. Telemetry has the same shape and limits as `POST /api/Device/telemetry`: power only updates the current power, and only a measured interval records energy, once even if it arrives twice. Both kinds of message show that the device is online. `{}` on the telemetry topic is enough for that.

- The identifier in the topic decides. One in the payload is ignored. A device whose identifier contains `/`, which new ones cannot, can only use HTTP.
- A message is dropped if it is larger than 4096 bytes, not valid, for an unknown or deleted device, or overlaps an interval that is already stored. It is also dropped if the device sends more than 5 a second after a first 300, or if 1000 are already waiting for the database. The log says why, without the payload and at most once a minute for each reason.
- Messages are also lost when the database fails to save them, while the API is away, and when the API stops before it has saved everything that is waiting. MQTT does not tell the device about any of this, so use HTTP for readings that must not get lost.
- Retained messages from before the API connected are ignored, because they do not show that a device is alive now. For the same reason, do not let the broker publish a valid status as the device's last will.
- Keep `MqttBroker__CleanSession` at its default of `true`. Otherwise the broker saves up messages while the API is away, and they count as sent when they arrive. With `true`, the API also adds random characters to `MqttBroker__ClientId` at each start, because a broker ends the older of two connections with the same ID.

After saving a message, the API updates the device's shadow and sends `ReceiveStatusUpdate(deviceId, status)` to every signed-in client on `/hubs/deviceStatus`. The status is `online` after telemetry, or the `on` or `off` that the device confirmed. No message is sent when a device goes silent; read `isOnline` from the API for that.

Hosted services cover data collection, energy monitoring/optimization, automation, and maintenance. Inspect registrations and implementations before changing lifetimes or removing seemingly unused types. [PredictionController](../API/Controllers/PredictionController.cs) and [AutomationRuleEngine](../Core/Services/AutomationRuleEngine.cs) share one simulated [prediction service](../Core/Services/PredictiveMaintenanceService.cs).

## Evidence limits

[UtilityPriceProvider](../Infrastructure/Services/UtilityPriceProvider.cs) supplies mock time-of-day prices, and [OpenWeatherMapProvider](../Infrastructure/Services/OpenWeatherMapProvider.cs) returns fixed sample weather. Predictive/UI paths include simulations and fallbacks. No checked-in reproducible benchmark supports historical claims about response latency, throughput, energy savings, predictive accuracy, or coverage percentages. Package references for Azure, schedulers, logging, or rate limiting do not establish active integrations; verify runtime calls in the host and services.

See [SETUP.md](../SETUP.md#containers-and-hosting) for container configuration and additional cloud-manifest gaps, [SECURITY.md](../SECURITY.md) for reporting/operational guidance, and [CHANGELOG.md](../CHANGELOG.md) for historical release notes. The changelog and ADRs retain their historical claims and decisions; this guide describes the current checkout.

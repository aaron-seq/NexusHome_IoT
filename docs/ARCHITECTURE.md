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
| [AuthController](../API/Controllers/AuthController.cs) | `/api/v1/Auth` (`POST login`, `refresh`, `logout`, `change-password`) |
| [AccountsController](../API/Controllers/AccountsController.cs) | `/api/v1/Accounts` |
| [SmartDevicesController](../API/Controllers/SmartDevicesController.cs) | `/api/v1/SmartDevices` |
| [DeviceController](../Controllers/DeviceController.cs) | `/api/Device` |
| [EnergyController](../Controllers/EnergyController.cs) | `/api/Energy` |
| [AutomationController](../Controllers/AutomationController.cs) | `/api/Automation`. [AutomationRuleEngine](../Core/Services/AutomationRuleEngine.cs) checks the [power rules](../SETUP.md#power-rules) every 30 seconds |
| [PredictionController](../API/Controllers/PredictionController.cs) | `/api/Prediction` |
| [AlertsController](../API/Controllers/AlertsController.cs) | `/api/v1/Alerts`. [OfflineAlertService](../Infrastructure/Services/OfflineAlertService.cs) raises an alert when a device goes offline; `/hubs/notifications` sends new ones as `ReceiveDeviceAlert` |

Controllers and hubs require `UserAccess`, except `change-password`, which any signed-in role may use. Accounts, and changes to devices and rules, require `AdminAccess`; see [household accounts](../SETUP.md#household-accounts). Only login, refresh, logout, the health probes and, in Development, Swagger are anonymous; refresh and logout identify the sign-in by its cookie. Login verifies BCrypt passwords, and [UserSession](../Core/Domain/UserSession.cs) holds one row per sign-in; see [first API use](../SETUP.md#first-api-use). [Program.cs](../Program.cs) maps `/hubs/deviceStatus`, `/hubs/energy`, and `/hubs/notifications`. Without Redis, SignalR remains local and device-shadow persistence is disabled. It also maps `/hubs/maintenance`, `/health/live` (independent of external services), and `/health/ready` (database check); see [setup details](../SETUP.md).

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
        M->>B: nexushome/commands/{id}
        A-->>C: 202 Accepted
    else No broker
        A-->>C: 503, nothing sent or queued
    end
```

[SmartDeviceManager](../Infrastructure/Services/SmartDeviceManager.cs) uses the EF context and the MQTT client directly; it does not go through the protocol bridges. [UnifiedProtocolBridge](../Infrastructure/Services/UnifiedProtocolBridge.cs) selects adapters using protocol/device mappings; [UniversalDeviceBridge](../Core/Services/UniversalDeviceBridge.cs) separately updates desired shadow state and uses device-ID prefixes to choose an adapter. Both are registered, but no controller or worker calls either. Their overlapping responsibilities need consumer/behavior evidence before consolidation.

[ADR-002](adr/ADR-002-mqtt-protocol.md) records the MQTT choice and trade-offs. [EnhancedMqttClientService](../Infrastructure/Services/EnhancedMqttClientService.cs) implements the client, [MqttConnectionService](../Infrastructure/Services/MqttConnectionService.cs) owns startup connection work, and [MqttBrokerSettings](../Infrastructure/Configuration/MqttBrokerSettings.cs) defines topic defaults. Matter handlers and adapters are implementation scaffolding, not certification or evidence of hardware interoperability.

Hosted services cover data collection, energy monitoring/optimization, automation, and maintenance. Inspect registrations and implementations before changing lifetimes or removing seemingly unused types. [PredictionController](../API/Controllers/PredictionController.cs) uses a simulated [prediction service](../Core/Services/PredictiveMaintenanceService.cs).

## Evidence limits

[UtilityPriceProvider](../Infrastructure/Services/UtilityPriceProvider.cs) supplies mock time-of-day prices, and [OpenWeatherMapProvider](../Infrastructure/Services/OpenWeatherMapProvider.cs) returns fixed sample weather. Predictive/UI paths include simulations and fallbacks. No checked-in reproducible benchmark supports historical claims about response latency, throughput, energy savings, predictive accuracy, or coverage percentages. Package references for Azure, schedulers, logging, or rate limiting do not establish active integrations; verify runtime calls in the host and services.

See [SETUP.md](../SETUP.md#containers-and-hosting) for container configuration and additional cloud-manifest gaps, [SECURITY.md](../SECURITY.md) for reporting/operational guidance, and [CHANGELOG.md](../CHANGELOG.md) for historical release notes. The changelog and ADRs retain their historical claims and decisions; this guide describes the current checkout.

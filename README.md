# NexusHome IoT

A smart-home backend in .NET 8 that you can read end to end: device registry, energy reports, JWT login and MQTT commands in one ASP.NET Core project.

[![CI](https://github.com/aaron-seq/NexusHome_IoT/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/aaron-seq/NexusHome_IoT/actions/workflows/ci.yml)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

[Quickstart](#quickstart) · [What works today](#what-works-today) · [How it fits together](#how-it-fits-together) · [Alternatives](#alternatives) · [Roadmap](#roadmap) · [Docs](#documentation) · [Contributing](CONTRIBUTING.md)

> [!IMPORTANT]
> This is a learning project, not a finished home hub. Several parts return simulated data, and the table below says which. Do not expose it to the internet or rely on it to control real equipment.

## Quickstart

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). No database, broker or Docker is required. The shell version of step 3 also uses `curl` and `jq`. To skip installing anything, [open the repository in a Codespace](https://codespaces.new/aaron-seq/NexusHome_IoT).

**1. Build**

```sh
git clone https://github.com/aaron-seq/NexusHome_IoT.git
cd NexusHome_IoT
dotnet restore NexusHome.IoT.sln
dotnet build NexusHome.IoT.sln --configuration Release --no-restore
```

**2. Start the API** with a local SQLite database and demo devices

```sh
dotnet run --project NexusHome.IoT.csproj --configuration Release --no-build --no-launch-profile -- --environment Development --urls http://localhost:5000
```

**3. Sign in and list the devices** from a second terminal, or explore the API in [Swagger](http://localhost:5000/swagger)

```sh
TOKEN=$(curl -s http://localhost:5000/api/v1/Auth/login -H 'Content-Type: application/json' -d '{"username":"admin","password":"Admin123!"}' | jq -r .token)
curl -s http://localhost:5000/api/Device -H "Authorization: Bearer $TOKEN" | jq '.[0]'
```

```json
{
  "id": 1,
  "deviceId": "smart-thermostat-01",
  "name": "Living Room Thermostat",
  "type": "ClimateControl",
  "location": "Living Room",
  "isOnline": true,
  "isActive": true,
  "powerConsumption": 149.77,
  "manufacturer": "NexusHome",
  "model": "TH-2000",
  "firmwareVersion": "2.1.0",
  "lastSeen": "2026-12-22T14:44:01.5918368"
}
```

<details>
<summary>The same step in Windows PowerShell</summary>

```powershell
$login = Invoke-RestMethod http://localhost:5000/api/v1/Auth/login -Method Post -ContentType application/json -Body '{"username":"admin","password":"Admin123!"}'
Invoke-RestMethod http://localhost:5000/api/Device -Headers @{ Authorization = "Bearer $($login.token)" } | Format-Table deviceId, name, type, isOnline
```

```text
deviceId            name                   type                   isOnline
--------            ----                   ----                   --------
smart-thermostat-01 Living Room Thermostat ClimateControl             True
smart-light-01      Kitchen Smart Light    LightingSystem             True
smart-plug-01       Bedroom Smart Plug     SmartOutlet                True
motion-sensor-01    Garage Motion Sensor   MotionDetector             True
energy-monitor-01   Main Power Monitor     ElectricityMeterDevice     True
```

</details>

`admin` / `Admin123!` is a public demo account that exists only in Development. [SETUP.md](SETUP.md) covers a real first administrator, SQL Server, Redis, MQTT and Docker Compose. If a step fails, see [troubleshooting](docs/TROUBLESHOOTING.md).

## What works today

| Area | Status | What the code does |
| --- | --- | --- |
| Device registry | Real | Stores and updates devices in SQLite or SQL Server. Deleting one marks it inactive ([SmartDeviceManager](Infrastructure/Services/SmartDeviceManager.cs)) |
| Login and roles | Real | BCrypt passwords and JWTs with roles. No refresh tokens yet ([AuthController](API/Controllers/AuthController.cs), [#37](https://github.com/aaron-seq/NexusHome_IoT/issues/37)) |
| Energy reports | Real queries, simulated readings in Development | Totals and costs come from stored readings, which devices post over HTTP. In Development only, a worker also invents a reading per online device every minute ([EnergyController](Controllers/EnergyController.cs), [DeviceDataCollectionService](Infrastructure/Services/DeviceDataCollectionService.cs)) |
| MQTT | Outbound only | Publishes a message when a device is added or toggled through `/api/v1/SmartDevices`; the older `/api/Device` toggle only updates the database. Incoming telemetry is not stored yet ([EnhancedMqttClientService](Infrastructure/Services/EnhancedMqttClientService.cs), [#60](https://github.com/aaron-seq/NexusHome_IoT/issues/60)) |
| Live updates (SignalR) | Connections only | Clients can connect to the hubs, but nothing sends messages to them yet ([hubs](Application/Hubs), [#60](https://github.com/aaron-seq/NexusHome_IoT/issues/60)) |
| Automation rules | One condition type | Rules are stored, but only `PredictionConfidence` conditions are evaluated, and matching actions are only logged ([AutomationRuleEngine](Core/Services/AutomationRuleEngine.cs)) |
| Matter and BLE | Simulated | Commissioning and device commands are stubs ([MatterService](Infrastructure/Services/MatterService.cs), [BleSimulationService](Infrastructure/Services/BleSimulationService.cs)) |
| Maintenance predictions | Simulated | The failure probability is a random number, because the ML.NET trainer is never started ([PredictiveMaintenanceService](AI/PredictiveMaintenanceService.cs)) |
| Energy optimisation | Placeholder | Returns fixed savings, and executing a plan does nothing ([EnergyOptimizationService](Core/Services/EnergyOptimizationService.cs)) |
| Weather and prices | Sample data | Fixed values, with no external calls ([weather](Infrastructure/Services/OpenWeatherMapProvider.cs), [prices](Infrastructure/Services/UtilityPriceProvider.cs)) |
| Email and SMS | Placeholder | Logged, never sent ([NotificationDispatcher](Core/Services/NotificationDispatcher.cs)) |
| Blazor client | Preview | Not yet connected to the API's login and routes ([#42](https://github.com/aaron-seq/NexusHome_IoT/issues/42)) |

## How it fits together

```mermaid
flowchart LR
    Client["Swagger or curl"] -->|"HTTP"| API["ASP.NET Core API"]
    API --> DB[("SQLite or SQL Server")]
    Workers["Background workers"] -->|"simulated readings, only in Development"| DB
    API -->|"device added or toggled"| Broker["MQTT broker (optional)"]
    API -.->|"planned: live updates"| Hubs["SignalR hubs"]
    Hubs -.->|"optional backplane"| Redis[("Redis")]
    Broker -.->|"planned: telemetry"| API
```

Dotted lines are optional or planned. The [architecture guide](docs/ARCHITECTURE.md) has the request flow, routes and design decisions.

| Path | Contents |
| --- | --- |
| [Program.cs](Program.cs) | Startup: services, authentication, middleware and routes |
| [API/](API), [Controllers/](Controllers) | HTTP controllers and middleware |
| [Application/](Application) | DTOs, validators and SignalR hubs |
| [Core/](Core) | Domain models and services |
| [Infrastructure/](Infrastructure) | Database, MQTT, Matter and background workers |
| [Tests/](Tests) | xUnit unit and HTTP integration tests |
| [NexusHome.Web/](NexusHome.Web) | Separate Blazor WebAssembly client |

## Alternatives

NexusHome is for reading and extending .NET code. If you want something else, these are better choices:

| You want | Use |
| --- | --- |
| To run your home today | [Home Assistant](https://github.com/home-assistant/core) or [openHAB](https://github.com/openhab/openhab-core) |
| To automate Home Assistant in C# | [NetDaemon](https://github.com/net-daemon/netdaemon) |
| A platform for managing fleets of IoT devices | [ThingsBoard](https://github.com/thingsboard/thingsboard) |
| Only an MQTT client or broker for .NET | [MQTTnet](https://github.com/dotnet/MQTTnet), which this project uses |

## Roadmap

Work is grouped into [milestones](https://github.com/aaron-seq/NexusHome_IoT/milestones). The next feature steps are [storing telemetry that arrives over MQTT](https://github.com/aaron-seq/NexusHome_IoT/issues/60) and [a one-command demo with simulated devices](https://github.com/aaron-seq/NexusHome_IoT/issues/61).

## Documentation

- [Setup and configuration](SETUP.md)
- [Architecture](docs/ARCHITECTURE.md) and decision records for [layering](docs/adr/ADR-001-clean-architecture.md) and [MQTT](docs/adr/ADR-002-mqtt-protocol.md)
- [Developer guide](docs/DEVELOPER_GUIDE.md): tests, formatting and common tasks
- [Troubleshooting](docs/TROUBLESHOOTING.md)
- [Security policy](SECURITY.md) and [changelog](CHANGELOG.md)

## Contributing

Issues labelled [good first issue](https://github.com/aaron-seq/NexusHome_IoT/labels/good%20first%20issue) are small and self-contained. Read [CONTRIBUTING.md](CONTRIBUTING.md) before you start, and follow the [code of conduct](CODE_OF_CONDUCT.md).

Released under the [MIT License](LICENSE).

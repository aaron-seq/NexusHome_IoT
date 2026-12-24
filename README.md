# NexusHome IoT

A smart home in .NET 10 that you can read end to end: devices over MQTT or HTTP, energy reports, alerts, rules and a web app, in one ASP.NET Core project.

[![CI](https://github.com/aaron-seq/NexusHome_IoT/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/aaron-seq/NexusHome_IoT/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

[Quickstart](#quickstart) · [What works today](#what-works-today) · [How it fits together](#how-it-fits-together) · [Alternatives](#alternatives) · [Roadmap](#roadmap) · [Docs](#documentation) · [Contributing](CONTRIBUTING.md)

With Docker Compose 2.20 or later, one command starts it with an MQTT broker and five simulated devices:

```sh
git clone https://github.com/aaron-seq/NexusHome_IoT.git
cd NexusHome_IoT
docker compose -f demo/compose.yml up --build
```

Then open [localhost:5080](http://localhost:5080) and sign in as `demo` with the password that the terminal shows. After about three minutes the washing machine has finished and the garage freezer has gone offline, and both have raised an alert. Ctrl+C stops the demo and keeps its data. `docker compose -f demo/compose.yml down -v --rmi local` deletes everything except `demo/secrets.env`, a copy of the password that you can delete too. On Linux, use Docker Engine 28 or later: with older ones, other computers on your network can reach the demo.

![The home page of the demo: four of five switches are on, the devices use 1.50 kW, energy today costs €0.05, a bar for the power that each room uses, and two open alerts](docs/images/demo.png)

> [!IMPORTANT]
> This is a learning project, not a finished home hub. Several parts return simulated data, and the table below says which. Do not expose it to the internet or rely on it to control real equipment.

## Quickstart

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). No database, broker or Docker is required. The shell version of step 3 also uses `curl` and `jq`. To skip installing anything, [open the repository in a Codespace](https://codespaces.new/aaron-seq/NexusHome_IoT).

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

**3. Open [localhost:5000](http://localhost:5000)** and sign in as `admin` with the password `Admin123!`

The same from a second terminal, or explore the API in [Swagger](http://localhost:5000/swagger):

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
  "lastSeen": "2026-12-22T14:44:01.5918368Z"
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
| Sign-in and roles | Real | BCrypt passwords, short-lived JWTs and refresh tokens. Administrators add household accounts, which can switch devices but not change them ([AuthController](API/Controllers/AuthController.cs), [AccountsController](API/Controllers/AccountsController.cs)) |
| Energy reports | Real, with simulated readings for the demo devices | Add up the [intervals](SETUP.md#energy-readings) that devices measured. In Development only, a worker invents a reading for each demo device every minute ([EnergyController](Controllers/EnergyController.cs), [DeviceDataCollectionService](Infrastructure/Services/DeviceDataCollectionService.cs)). Costs use [the price that you set](SETUP.md#costs-and-days) |
| Energy forecast | Real | The average of the last seven days for each hour of the day (UTC), once there is enough history ([EnergyController](Controllers/EnergyController.cs)) |
| MQTT | Real | Devices [report](docs/ARCHITECTURE.md#mqtt-topics) power and energy and receive commands. A command counts as sent only when the broker confirms it ([MqttIntakeService](Infrastructure/Services/MqttIntakeService.cs)) |
| Live updates (SignalR) | Real for devices and alerts | `/hubs/deviceStatus` and `/hubs/notifications` send messages. `/hubs/energy` and `/hubs/maintenance` accept connections and send nothing ([hubs](Application/Hubs)) |
| Alerts | Real | One when a device stops reporting, and one when a power rule matches ([OfflineAlertService](Infrastructure/Services/OfflineAlertService.cs)) |
| Automation rules | One kind | [Power rules](SETUP.md#power-rules), such as "below 5 watts for 3 minutes", create an alert. Rules do not switch devices ([AutomationRuleEngine](Core/Services/AutomationRuleEngine.cs)) |
| Matter and BLE | Simulated | Commissioning and device commands are stubs ([MatterService](Infrastructure/Services/MatterService.cs), [BleSimulationService](Infrastructure/Services/BleSimulationService.cs)) |
| Maintenance predictions | Simulated | The failure probability is a random number; there is no model ([PredictiveMaintenanceService](Core/Services/PredictiveMaintenanceService.cs)) |
| Energy optimisation | Placeholder | A background worker ranks plans with fixed savings, and executing one does nothing ([EnergyOptimizationService](Core/Services/EnergyOptimizationService.cs)) |
| Web app | Real | Shows only stored data, on phones and computers, in light and dark ([NexusHome.Web](NexusHome.Web)) |
| Email, SMS and push | Not available | Alerts appear in the web app and the API |

## How it fits together

```mermaid
flowchart LR
    Browser["Web app"] -->|"HTTP"| API["ASP.NET Core API"]
    API -.->|"live updates (SignalR)"| Browser
    Device["Devices"] -->|"telemetry over HTTP"| API
    Device <-->|"telemetry, commands"| Broker["MQTT broker (optional)"]
    Broker <--> API
    API --> DB[("SQLite or SQL Server")]
    Workers["Background workers"] -->|"offline alerts, power rules"| DB
    API -.->|"optional: shared state"| Redis[("Redis")]
```

Dotted lines are optional or live updates. The [architecture guide](docs/ARCHITECTURE.md) has the request flow, routes and design decisions.

| Path | Contents |
| --- | --- |
| [Program.cs](Program.cs) | Startup: services, authentication, middleware and routes |
| [API/](API), [Controllers/](Controllers) | HTTP controllers and middleware |
| [Application/](Application) | DTOs and SignalR hubs |
| [Core/](Core) | Domain models and services |
| [Infrastructure/](Infrastructure) | Database, MQTT, Matter and background workers |
| [Tests/](Tests) | xUnit unit, HTTP and browser tests |
| [NexusHome.Web/](NexusHome.Web) | Blazor WebAssembly client, served by the API |
| [NexusHome.Simulator/](NexusHome.Simulator), [demo/](demo) | Simulated devices and the Compose file that starts the demo |

## Alternatives

NexusHome is for reading and extending .NET code. If you want something else, these are better choices:

| You want | Use |
| --- | --- |
| To run your home today | [Home Assistant](https://github.com/home-assistant/core) or [openHAB](https://github.com/openhab/openhab-core) |
| To automate Home Assistant in C# | [NetDaemon](https://github.com/net-daemon/netdaemon) |
| A platform for managing fleets of IoT devices | [ThingsBoard](https://github.com/thingsboard/thingsboard) |
| Only an MQTT client or broker for .NET | [MQTTnet](https://github.com/dotnet/MQTTnet), which this project uses |

## Roadmap

Work is grouped into [milestones](https://github.com/aaron-seq/NexusHome_IoT/milestones). Help is most useful with the parts that the table above calls simulated or placeholders.

## Documentation

- [Setup and configuration](SETUP.md)
- [Architecture](docs/ARCHITECTURE.md) and decision records for [layering](docs/adr/ADR-001-clean-architecture.md), [MQTT](docs/adr/ADR-002-mqtt-protocol.md), [SQLite upgrades](docs/adr/ADR-003-sqlite-migrations.md) and [energy retention](docs/adr/ADR-004-energy-retention.md)
- [Developer guide](docs/DEVELOPER_GUIDE.md): tests, formatting and common tasks
- [Troubleshooting](docs/TROUBLESHOOTING.md)
- [Security policy](SECURITY.md) and [changelog](CHANGELOG.md)

## Contributing

Issues labelled [good first issue](https://github.com/aaron-seq/NexusHome_IoT/labels/good%20first%20issue) are small and self-contained. Read [CONTRIBUTING.md](CONTRIBUTING.md) before you start, and follow the [code of conduct](CODE_OF_CONDUCT.md).

Released under the [MIT License](LICENSE).

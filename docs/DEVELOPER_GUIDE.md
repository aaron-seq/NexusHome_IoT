# Developer guide

Use [SETUP.md](../SETUP.md) for installation and configuration, [ARCHITECTURE.md](../ARCHITECTURE.md) to find components, and [TROUBLESHOOTING.md](../TROUBLESHOOTING.md) for failures.

## Checks

Name the solution explicitly: the root contains both a `.sln` and `.csproj`. The browser tests need Google Chrome.

```sh
dotnet restore NexusHome.IoT.sln
dotnet build NexusHome.IoT.sln --configuration Release --no-restore
dotnet test NexusHome.IoT.sln --configuration Release --no-build
dotnet format NexusHome.IoT.sln --verify-no-changes --no-restore
```

The [quickstart workflow](../.github/workflows/quickstart.yml) runs the README quickstart on Linux and Windows, so change both together. It also starts the Compose stack in Production and signs in as the first administrator. The [CI workflow](../.github/workflows/ci.yml) builds the API/test solution, runs tests with coverage, audits dependencies, builds and probes the API image, and scans the repository. Formatting is a local check; CI does not currently run it or enforce a coverage threshold. Report existing warnings and documented skips separately from regressions.

The Blazor client is outside the solution/CI; build it separately with `dotnet build NexusHome.Web/NexusHome.Web.csproj --configuration Release` when changing client files ([#39](https://github.com/aaron-seq/NexusHome_IoT/issues/39)).

## Tests

Tests use `Category` traits to distinguish unit and integration tests. Use the Category filter to select a subset:

```sh
dotnet test NexusHome.IoT.sln --filter Category=Unit
dotnet test NexusHome.IoT.sln --filter Category=Integration
dotnet test NexusHome.IoT.sln --collect:"XPlat Code Coverage" --results-directory ./TestResults
```

There are currently 52 Unit and 16 Integration tests carrying Category traits. The `ClusterHandlerTests` and `CorsOriginsTests` files contain 32 tests without Category traits yet. Consequently, the Unit filter selects 52 tests, not all unit tests.

Coverage output is reproducible and ignored. The integration fixture replaces database/services and creates its in-memory schema; it does not provision the API's SQL Server database. Issue [#35](https://github.com/aaron-seq/NexusHome_IoT/issues/35) tracks the incomplete behavior behind existing skips. Preserve those assertions and their reasons until the behavior is implemented.
Coverage output is reproducible and ignored. The integration tests use an in-memory database or SQLite. The SQL Server tests run only when `TEST_SQLSERVER_CONNECTION` is set, as it is in CI.

`make` is optional. [Makefile](../Makefile) wraps these commands and container tools. `make smoke` uses a POSIX shell to start/probe the API; use the README commands and HTTP probes directly in PowerShell. `make clean` uses `dotnet clean` for the selected configuration and retains persistent data. For API development, use `make run` or `dotnet watch --project NexusHome.IoT.csproj run -- --environment Development`. `dotnet format` is built into the SDK.

## Common tasks
- **Device type:** update `DeviceCategory` in [Models.cs](../Core/Domain/Models.cs), relevant manager/adapter mappings, DTOs, and meaningful service tests.

- **HTTP endpoint:** extend the appropriate controller under `Controllers/` or `API/Controllers/`, keep its route/authentication contract explicit, and add DTO/validator and HTTP tests where needed. Validator classes alone do not establish runtime validation; check registration in [Program.cs](../Program.cs).
- **HTTP endpoint:** extend the appropriate controller under `Controllers/` or `API/Controllers/`, keep its route/authentication contract explicit (without an attribute it needs a signed-in user), and add HTTP tests. Validate requests with data annotations on the DTO; `[ApiController]` returns `400` for them.
- **Dependency:** inspect source, DI, scripts, runtime assets, and packaging before removal. Use the package manager, preserve required transitive behavior, and verify restore/build/test/publish.
- **Schema:** follow [database provisioning](../SETUP.md#database-provisioning); review migrations and backup/recovery before touching existing data.

## Debugging

In browser DevTools, inspect the WebSocket requests to `/hubs/deviceStatus` and `/hubs/notifications`, and check the sign-in before you look for a transport error. [LiveUpdates.cs](../NexusHome.Web/Services/LiveUpdates.cs) has the event names and reconnects.

For MQTT, subscribe using credentials/TLS matching your development broker. With the Compose broker, `MQTT_PASSWORD` is the value of `MqttBroker__Password` in `.env`:

```sh
mosquitto_sub -h localhost -u nexususer -P "$MQTT_PASSWORD" -t "nexushome/#" -v
```

Logging goes through Serilog, so levels come from the `Serilog` section; `Logging:LogLevel` has no effect. For SQL queries, set `Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore.Database.Command` to `Information` in local development configuration. Review logs for sensitive values before sharing them. Runtime controls and service registrations live in [Program.cs](../Program.cs), not merely in package references or configuration examples.

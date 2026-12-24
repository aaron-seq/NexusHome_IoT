# Setup and configuration

Use the [README quickstart](README.md#quickstart) to restore, build, and start the API. The solution includes the API, its tests and [NexusHome.Web](NexusHome.Web/NexusHome.Web.csproj), the Blazor web client that the API serves. Development defaults to local SQLite and demo data; Docker, SQL Server, Redis, and MQTT are optional for inspecting the API.

## Configuration

The API reads [appsettings.json](appsettings.json), environment-specific overrides, process environment variables, and command-line settings through [Program.cs](Program.cs). Double underscores select nested environment settings. `dotnet run` does **not** load `.env` files automatically; Docker Compose uses `.env` for interpolation and passes only variables listed in its service definition.

| Setting | Purpose |
| --- | --- |
| `Database__Provider` | `SqlServer`, `Sqlite`, or `InMemory`; Development selects SQLite. |
| `ConnectionStrings__DefaultConnection` | Provider-specific database connection string. Use `localhost` for host SQL Server and `sqlserver` inside Compose. |
| `ConnectionStrings__Redis` | Optional Redis connection for device shadows and the SignalR backplane. Empty means local SignalR and disabled shadow persistence. |
| `JwtAuthentication__SecretKey`, `Issuer`, `Audience`, `ExpirationMinutes`, `RefreshTokenExpirationDays` | Prefix each key with `JwtAuthentication__`. Supply a private signing key of at least 32 characters outside Development; examples from this repository are refused. Without one, Development uses a random key, so sign in or refresh again after a restart. Access tokens last 15 minutes, or 60 in Development. A sign-in ends after 7 days without a refresh. |
| `RateLimit__AttemptsPerAddress`, `AttemptsPerAccount` | Prefix each key with `RateLimit__`. How often per minute one client address (10) and all clients together for one account (30) may each sign in, refresh and change a password. The API reads `X-Forwarded-For` only from a proxy on the same machine; clients behind any other proxy count as one address. |
| `InitialAdmin__Password`, `Username`, `Email` | Prefix each key with `InitialAdmin__`. Creates the [first administrator](#first-administrator) while no user accounts exist. |
| `MqttBroker__Host`, `Port`, `Username`, `Password`, `UseTls` | Prefix each key with `MqttBroker__`; match the broker's authentication and transport. With `UseTls`, the computer or container that runs the API must trust the broker's certificate, which is not checked for revocation; TLS brokers usually listen on 8883. |
| `DeviceConfiguration__MaxOfflineTimeMinutes` | Whole minutes, at least 1 (default 5). A device is online while its last report is at most this old, including one stamped slightly in the future; until its first report it is offline. Use at least twice the interval at which your devices report. Read at startup, and then applies to existing devices too. In Development, simulated readings count as reports, so a device that has reported once stays online. |
| `Cors__AllowedOrigins` | Allowed browser origins; comma-separated values or indexed configuration entries. See [CorsOrigins](Infrastructure/Configuration/CorsOrigins.cs). |
| `WeatherApi__ApiKey`, `BaseUrl`, `Location`, `Units` | Prefix each key with `WeatherApi__`. The current [weather provider](Infrastructure/Services/OpenWeatherMapProvider.cs) returns fixed sample data. |

For a disposable local API session with no database file:

```sh
dotnet run --project NexusHome.IoT.csproj --configuration Release --no-build --no-launch-profile -- --environment Development --urls http://localhost:5000 --Database:Provider InMemory
```

Running `dotnet run --project NexusHome.IoT.csproj` without extra flags uses the `http` profile in [Properties/launchSettings.json](Properties/launchSettings.json), which starts the API in Development on http://localhost:5000.

For persistent local development, use the README command, which loads the SQLite development settings. Keep the resulting database and logs private. For host overrides, use process variables or initialize .NET user secrets for the API project. Keep secrets out of commits and terminal transcripts; see [SECURITY.md](SECURITY.md).

## First API use

Open [Swagger](http://localhost:5000/swagger), [liveness](http://localhost:5000/health/live), and [readiness](http://localhost:5000/health/ready). Development seeding creates `admin` / `Admin123!` if no users exist. These are public demo credentials: use them only in an isolated development environment and never expose that account publicly.

Login with `POST /api/v1/Auth/login` and a JSON body containing `username` and `password`. Add the returned token to Swagger's authorization field or send `Authorization: Bearer <token>`. The [login handler](API/Controllers/AuthController.cs) verifies BCrypt hashes. See the [route table](docs/ARCHITECTURE.md#http-and-real-time-contracts) for the two API route families.

Login also sets the cookie `nexushome-refresh`, which scripts cannot read. Before the access token expires, send `POST /api/v1/Auth/refresh` without a body to get a new access token and a new cookie; `POST /api/v1/Auth/logout` ends the sign-in. Each cookie works once, and using an old one ends the sign-in, so browser tabs must take turns. The cookie is sent only to paths spelled exactly `/api/v1/Auth`. Only a client served from the API's own origin is supported for refreshing. With curl, use the same file for `--cookie` and `--cookie-jar`.

### First administrator

Outside Development no account and no demo data are created for you. On the first start against an empty database, supply a password of at least 12 characters through your process manager, secret store or Compose `.env`:

| Variable | Default |
| --- | --- |
| `InitialAdmin__Password` | None. Without it the API logs a warning and nobody can sign in. |
| `InitialAdmin__Username` | `admin` |
| `InitialAdmin__Email` | `admin@nexushome.local` |

The API creates one `Administrator` and never logs the password. The settings are read only while the `Users` table is empty, so later restarts ignore them; remove `InitialAdmin__Password` once you have signed in. There is no endpoint yet for adding more users.

To change your own password, send `currentPassword` and `newPassword` to `POST /api/v1/Auth/change-password` with your token. The new password needs at least 12 characters and at most 72 bytes. The change ends your other sign-ins: they cannot refresh, and an access token they already hold stops working within 15 minutes (60 in Development).

## Database provisioning

[Program.cs](Program.cs) initializes the database before starting the listener: SQL Server applies the checked-in [migrations](Infrastructure/Data/Migrations), while SQLite and InMemory call `EnsureCreated`. [DatabaseSeeder](Infrastructure/Data/DatabaseSeeder.cs) inserts demo entities and the demo administrator only in Development. Initialization errors are logged; check readiness as well as liveness.

`EnsureCreated` does not upgrade an existing SQLite schema. Review a provider-specific upgrade/backup plan before changing persisted models ([#40](https://github.com/aaron-seq/NexusHome_IoT/issues/40)). Do not reset databases or delete `.db` files as routine cleanup. A SQLite file from before refresh tokens has no `UserSessions` table, so signing in fails; start with a new file name in `ConnectionStrings__DefaultConnection` and keep the old file.

For deliberate SQL Server schema work, install a `dotnet-ef` tool version matching the project's EF version and specify the target project:

```sh
dotnet ef migrations add MigrationName --project NexusHome.IoT.csproj --output-dir Infrastructure/Data/Migrations
dotnet ef migrations script --idempotent --project NexusHome.IoT.csproj --output schema.sql
```

Review generated SQL, back up existing data, and test migrations/rollback on a disposable database before deployment. Runtime startup currently applies SQL Server migrations automatically; account for that when coordinating production changes.

## Dependency services and containers

Docker Desktop must be running. Copy [.env.example](.env.example) to a local `.env`, replace placeholders, and ensure SQL/Redis credentials and connection strings agree. `ASPNETCORE_ENVIRONMENT` in `.env` starts as `Development`, which seeds the public demo account; set it to `Production` and supply `InitialAdmin__Password` for anything you keep. Container DNS names in `.env` are for the Compose network, not a host `dotnet run` process. [docker-compose.yml](docker-compose.yml) selects SQL Server explicitly and forwards the weather key from `WEATHER_API_KEY`.

```sh
docker compose config --quiet
docker compose up -d --build
docker compose ps
docker compose logs -f nexushome-app
docker compose down
```

The API is available on host port 5000, with SQL Server on 1433 and Redis on 6379. These three are published only on this computer (on Linux, this needs Docker Engine 28 or later); to reach the API from other devices, put a reverse proxy with TLS in front of it. MQTT on 1883 and MQTT WebSockets on 9001 are published on all interfaces so that devices can connect. The broker mounts [Configuration/mosquitto.conf](Configuration/mosquitto.conf); it refuses clients without a [login](#mqtt-logins), and its traffic is not encrypted, so keep it on a trusted network. Docker volumes preserve database, broker, logs, uploads, and application data. Avoid `down -v` or global pruning as troubleshooting shortcuts.

[Dockerfile](Dockerfile) builds the API with the [web client](#web-client), includes `curl` for its `/health/live` probe, and runs as a non-root user on port 8080 with writable paths under `/app`. To build the image alone:

```sh
docker build -t nexushome-iot:dev -f Dockerfile .
```

### MQTT logins

`MqttBroker__Username` and `MqttBroker__Password` in `.env` are the API's own login. Compose gives them to both the API and the broker, which will not start while either is empty or the password is still a `CHANGE_ME` value. After changing the password, start the stack again with the same `docker compose` command as before. In production that includes both `-f` files; without them Compose publishes the broker port again.

Give every other client, such as a device, its own login. The first command asks for a password:

```sh
docker compose exec mqtt-broker mosquitto_passwd /mosquitto/data/passwords lamp-1
docker compose restart mqtt-broker
```

To remove one, use `mosquitto_passwd -D` with the same file and name, then restart the broker. Do the same for the old name after changing `MqttBroker__Username`. Any login can read and publish every topic.

The [production overlay](docker-compose.prod.yml) publishes no broker port, so only containers on the Compose network can connect. Before you publish one for real devices, add a TLS listener to [mosquitto.conf](Configuration/mosquitto.conf).

## Web client

The API serves the web client, so there is nothing else to run or deploy: open the API's own address, such as [localhost:5000](http://localhost:5000), and sign in. `dotnet run` in Development, `dotnet publish` and the Docker image all include it. A `GET` address without a file extension opens a page of the client, unless it starts with `/api`, `/hubs`, `/health` or `/swagger`.

Reach it over HTTPS from other devices, through the reverse proxy that you need for the API anyway. It must pass every path to the API, including WebSockets on `/hubs`, and keep its address at the root of a host name. Over plain HTTP, browsers other than on localhost cannot coordinate tabs, so opening several at once can sign you out.

The access token stays in memory. A reload signs in again with the `nexushome-refresh` cookie, which works only when the API serves the client.

To work on the client with live reload, start the API on port 5000 and then the client's own server on [localhost:5179](http://localhost:5179):

```sh
dotnet watch --project NexusHome.Web/NexusHome.Web.csproj
```

It reads the API's address from [appsettings.DevServer.json](NexusHome.Web/wwwroot/appsettings.DevServer.json), and the API's default `Cors__AllowedOrigins` permits port 5179. There, a reload asks you to sign in again. `ApiBaseUrl` is public: never put a secret in the client's settings.

The [browser tests](Tests/Browser/WebClientTests.cs) need Google Chrome. They start the built API themselves, with demo data in a temporary SQLite file, and CI keeps their screenshots with the test results:

```sh
dotnet test --filter Category=Browser
```

## Containers and hosting

Docker Compose is the supported way to host the API. CI starts it in Production, takes it down, starts it again and checks that the data is still there. The [production overlay](docker-compose.prod.yml) closes the remaining ports and limits resources; CI checks its configuration but does not start it. There are no templates for cloud platforms; on one, run the [Dockerfile](Dockerfile) image with an external SQL Server, probe `/health/ready`, and set secrets in the platform's own settings.

See [troubleshooting](docs/TROUBLESHOOTING.md) for failed probes, credentials, and connection diagnostics; preserve data volumes while investigating.

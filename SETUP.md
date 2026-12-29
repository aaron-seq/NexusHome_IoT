# Setup and configuration

Use the [README quickstart](README.md#quickstart) to restore, build, and start the API. The solution includes the API, its tests, [NexusHome.Web](NexusHome.Web/NexusHome.Web.csproj), the Blazor web client that the API serves, and [NexusHome.Simulator](NexusHome.Simulator/Program.cs), the devices of the [demo](README.md). Development defaults to local SQLite and demo data; Docker, SQL Server, Redis, and MQTT are optional for inspecting the API.

## Configuration

The API reads [appsettings.json](appsettings.json), environment-specific overrides, process environment variables, and command-line settings through [Program.cs](Program.cs). Double underscores select nested environment settings. `dotnet run` does **not** load `.env` files automatically; Docker Compose uses `.env` for interpolation and passes only variables listed in its service definition.

To load a changed setting, restart the API. With Compose, run `docker compose up -d` instead, with the same `-f` options as before: `docker compose restart` keeps the old values.

| Setting | Purpose |
| --- | --- |
| `Database__Provider` | `SqlServer`, `Sqlite`, or `InMemory`; Development selects SQLite. |
| `ConnectionStrings__DefaultConnection` | Provider-specific database connection string. Use `localhost` for host SQL Server and `sqlserver` inside Compose. Empty with SQLite means `nexushome.db` in the folder where the API starts; in the Docker image, set `Data Source=/app/data/nexushome.db` so that the file is on the volume. |
| `ConnectionStrings__Redis` | Optional Redis connection for device shadows and the SignalR backplane. Empty means local SignalR and disabled shadow persistence. |
| `JwtAuthentication__SecretKey`, `Issuer`, `Audience`, `ExpirationMinutes`, `RefreshTokenExpirationDays` | Prefix each key with `JwtAuthentication__`. Supply a private signing key of at least 32 characters outside Development; examples from this repository are refused. Without one, Development uses a random key, so sign in or refresh again after a restart. Access tokens last 15 minutes, or 60 in Development; the API does not start with less than 1. A sign-in ends after 7 days without a refresh; each refresh starts the 7 days again, and there is no other limit. `RefreshTokenExpirationDays` can be 1 to 365. |
| `RateLimit__AttemptsPerAddress`, `AttemptsPerAccount` | Prefix each key with `RateLimit__`. How often per minute one client address (10) and all clients together for one account (30) may each sign in, refresh and change a password. Adding an account has the same limit per address. Clients behind a proxy that is not trusted (see `ForwardedHeaders__TrustedProxies`) count as one address. |
| `RateLimit__PermitLimit`, `WindowSeconds` | All other API requests: 1,000 per 60 seconds for each client address. |
| `ForwardedHeaders__TrustedProxies` | Comma-separated IP addresses or networks (`10.0.0.0/24`) of the reverse proxies whose `X-Forwarded-For` and `X-Forwarded-Proto` headers the API believes. Empty means only a proxy on the same machine; Compose also trusts its [network gateway](#dependency-services-and-containers). List only proxies, because whoever is listed can claim any client address. |
| `Security__UseHttpsRedirection` | Redirects plain HTTP to HTTPS, for an API with its own certificate. On by default, except in Development. Set it to `false` behind a reverse proxy that handles TLS, as Compose does. |
| `InitialAdmin__Password`, `Username`, `Email` | Prefix each key with `InitialAdmin__`. Creates the [first administrator](#first-administrator) while no user accounts exist. |
| `MqttBroker__Host`, `Port`, `Username`, `Password`, `UseTls` | Prefix each key with `MqttBroker__`; match the broker's authentication and transport. With `UseTls`, the computer or container that runs the API must trust the broker's certificate, which is not checked for revocation; TLS brokers usually listen on 8883. |
| `DeviceConfiguration__MaxOfflineTimeMinutes` | Whole minutes, at least 1 (default 5). A device is online while its last report is at most this old, including one stamped slightly in the future; until its first report it is offline. Use at least twice the interval at which your devices report. Read at startup, and then applies to existing devices too. In Development, simulated readings keep the demo devices online; a device that you register follows its own reports. |
| `EnergyRetention__RawReadingDays`, `DryRun` | Prefix each key with `EnergyRetention__`. After how many days, 7 to 3650, readings are [combined into hourly ones](#keeping-the-history-small) and the originals deleted for good. Empty, the default, keeps every reading. `DryRun` is `true` until you set it to `false`: the API then only logs what it would delete. |
| `EnergyPrice__PerKwh`, `Currency` | Prefix each key with `EnergyPrice__`. What you pay for a kilowatt-hour, 0 to 1000000 with a decimal point, such as `0.30`, and its currency as an ISO 4217 code, such as `EUR` or `INR`. Set both or neither; the API does not start with only one or with another value. Without them there are [no costs](#costs-and-days). |
| `Cors__AllowedOrigins` | Other origins whose pages may call the API from a browser; comma-separated values or indexed configuration entries. In Development the default is `localhost` on ports 5000, 5001 and 5179, otherwise none. The [web client](#web-client) that the API serves needs no entry. See [CorsOrigins](Infrastructure/Configuration/CorsOrigins.cs). |
| `EnergyOptimization__EnableAutomaticOptimization`, `OptimizationIntervalMinutes` | Prefix each key with `EnergyOptimization__`. `false` stops the scheduled optimization worker, including its database queries. The interval is 1 to 1440 minutes, 5 by default; the API does not start with another value. `EnergyManagement__OptimizationIntervalMinutes`, which earlier versions read, is no longer used. The strategies are placeholders, so the worker changes nothing yet. |

For a disposable local API session with no database file:

```sh
dotnet run --project NexusHome.IoT.csproj --configuration Release --no-build --no-launch-profile -- --environment Development --urls http://localhost:5000 --Database:Provider InMemory
```

Running `dotnet run --project NexusHome.IoT.csproj` without extra flags uses the `http` profile in [Properties/launchSettings.json](Properties/launchSettings.json), which starts the API in Development on http://localhost:5000.

For persistent local development, use the README command, which loads the SQLite development settings. Keep the resulting database and logs private. For host overrides, use process variables or initialize .NET user secrets for the API project. Keep secrets out of commits and terminal transcripts; see [SECURITY.md](SECURITY.md).

## First API use

Open [Swagger](http://localhost:5000/swagger), [liveness](http://localhost:5000/health/live), and [readiness](http://localhost:5000/health/ready). Development seeding creates `admin` / `Admin123!` if no users exist. These are public demo credentials: use them only in an isolated development environment and never expose that account publicly.

Login with `POST /api/v1/Auth/login` and a JSON body containing `username` and `password`. Add the returned token to Swagger's authorization field or send `Authorization: Bearer <token>`. The [login handler](API/Controllers/AuthController.cs) verifies BCrypt hashes. See the [route table](docs/ARCHITECTURE.md#http-and-real-time-contracts) for the two API route families.

Login also sets the cookie `nexushome-refresh`, which scripts cannot read. Before the access token expires, send `POST /api/v1/Auth/refresh` without a body to get a new access token and a new cookie; `POST /api/v1/Auth/logout` ends the sign-in. Each cookie works once, and using an old one ends the sign-in, so browser tabs must take turns. If the answer to a refresh is lost, for example because the connection drops, the browser still holds the old cookie and you have to sign in again. The cookie is sent only to paths spelled exactly `/api/v1/Auth`. Only a client served from the API's own origin is supported for refreshing. With curl, use the same file for `--cookie` and `--cookie-jar`.

### First administrator

Outside Development no account and no demo data are created for you. On the first start against an empty database, supply a password of at least 12 characters through your process manager, secret store or Compose `.env`:

| Variable | Default |
| --- | --- |
| `InitialAdmin__Password` | None. Without it the API logs a warning and nobody can sign in. At least 12 characters and at most 72 bytes; otherwise the API logs an error and creates no account. |
| `InitialAdmin__Username` | `admin` |
| `InitialAdmin__Email` | `admin@nexushome.local` |

The API creates one `Administrator` and never logs the password. The settings are read only while the `Users` table is empty, so later restarts ignore them; remove `InitialAdmin__Password` once you have signed in.

To change your own password, send `currentPassword` and `newPassword` to `POST /api/v1/Auth/change-password` with your token. The new password needs at least 12 characters and at most 72 bytes. The change renews your own refresh cookie and ends your other sign-ins and their live connections at once.

### Household accounts

Administrators manage accounts at `/api/v1/Accounts`:

| Request | Body | Result |
| --- | --- | --- |
| `GET` | | All accounts, by user name |
| `POST` | `{"username": "anna", "temporaryPassword": "...", "role": "User"}` | Adds an account. Without `role` it is a `User` |
| `PATCH /{id}` | `{"isActive": false}`, `{"role": "Administrator"}` or both | Disables or enables an account, or changes its role |

- A user name has 1 to 50 letters (a to z), digits or `.` `_` `-`, and starts with a letter or digit. Names that differ only in case count as the same, also when signing in.
- Whoever signs in with the temporary password, which follows the same rules as any other, gets `"mustChangePassword": true`. Until they choose their own with `change-password`, every other request gets 403.
- A `User` sees everything, switches devices with `toggle`, acknowledges alerts and may send telemetry. Adding, editing and deleting devices, sending other commands, changing rules and managing accounts need an `Administrator`.
- Disabling an account ends its sign-ins and live connections at once. A new role counts from the next request.
- The last active administrator cannot be disabled or become a `User`. An administrator who still has a temporary password does not count.
- Accounts cannot be deleted, and nobody can reset a password. Someone who forgets theirs needs a new account.
- If you go back to a version without household accounts, disabled accounts can sign in again, and accounts that still have a temporary password cannot sign in.

## Database provisioning

[Program.cs](Program.cs) brings the database up to date before starting the listener: SQL Server applies [these migrations](Infrastructure/Data/Migrations) and SQLite [its own](Infrastructure/Data/SqliteMigrations) ([why](docs/adr/ADR-003-sqlite-migrations.md)). InMemory starts empty each time. [DatabaseSeeder](Infrastructure/Data/DatabaseSeeder.cs) inserts demo entities and the demo administrator only in Development.

If this fails, the reason is in the log, `/health/ready` answers 503 while migrations are missing, and `/health/live` answers 200.

Until the database is up to date, or that has failed, the API answers nothing, not even `/health/live`. Upgrading a large database can take long, so Docker waits 10 minutes before it calls the container unhealthy. On a platform that restarts containers when liveness fails, add a startup probe or a longer delay, because a restart interrupts the upgrade.

### Existing SQLite files

A new version upgrades your SQLite file when it starts. Before it changes anything it writes a copy next to the file, such as `nexushome.before-20261224093000123.db`, and logs where. The copy needs as much free space as the file, holds the same password hashes, and is yours to delete.

To go back, stop the API and start the earlier version with `ConnectionStrings__DefaultConnection` set to `Data Source=<path of the copy>`; this version would upgrade the copy again. The copy does not have what changed after the upgrade.

If an upgrade fails, your rows stay in the file and nothing more is written to it. Fix the cause in the log and restart the API: it does not try again by itself. Each failed start can leave a copy behind.

A file from before these migrations whose schema matches no version is not changed or copied, and the API stays not ready. One table, index, view or trigger of your own is enough for that; the log names what differs. Stop the API, copy the file, undo the difference, for example with the `sqlite3` tool, and start again. You can add your own index or view back after the upgrade. Do not delete `.db` files as routine cleanup.

### Changing the schema

A changed entity needs a migration for each provider. Install a `dotnet-ef` tool version that matches the project's EF version, then:

```sh
dotnet ef migrations add MigrationName --project NexusHome.IoT.csproj --context SmartHomeDbContext
dotnet ef migrations add MigrationName --project NexusHome.IoT.csproj --context SqliteSmartHomeDbContext
dotnet ef migrations script --idempotent --project NexusHome.IoT.csproj --context SmartHomeDbContext --output schema.sql
```

Review what they generate. SQLite cannot alter or drop a column or a foreign key, so EF Core copies the whole table instead, and not in one transaction. Avoid that where you can. Back up existing data and test migrations and rollback on a disposable database before deployment: a start applies them automatically, also in production.

## Energy readings

Energy is recorded from measured intervals, not from the number of reports. Send them to `POST /api/Device/telemetry`:

```json
{
  "deviceId": "hallway-meter-01",
  "powerConsumption": 950,
  "interval": { "start": "2026-03-01T10:00:00Z", "end": "2026-03-01T10:15:00Z", "averageWatts": 1000 }
}
```

- `powerConsumption` is the power in watts right now. It is optional, updates the device, and records no energy.
- `interval` is optional and records `averageWatts` / 1000 × hours, here 0.25 kWh.
- Power is 0 to 100,000 W. `voltage`, `current`, `frequency` and `powerFactor` are optional and limited to what their columns hold. An interval is at most 24 hours long, ends at most 5 minutes in the future, and its times end in `Z` or a UTC offset. Anything else gets `400`.
- Sending the same interval again gets `202` and counts once. An interval that overlaps a different one of the same device gets `409` and changes nothing. Gaps and late intervals are fine.
- Reports count an interval on the day when it starts, and leave out one that starts exactly at `to`. The forecast spreads it over the hours it covers.
- `averageConsumption` and `peakConsumption` are kWh per measured hour of a device, whatever the length of its intervals. They are missing when the period has no intervals.

Readings stored before this contract have no interval and are called legacy. Each was counted as a full hour, so a device that reported every minute shows about 60 times its real use. Their values are kept and never recalculated, because their real length is unknown. Reports still include them and show their share as `legacyConsumption`, `legacyEnergy` and `legacyCost`, device history marks them `isLegacy`, and the average, the peak and the forecast leave them out.

Going back to a migration before `AddEnergyIntervals` removes the end of every interval and rounds energy and cost to fewer digits. Measured readings then look like legacy ones, and migrating forward again does not undo this, so make a backup first.

In Development, the demo devices get a simulated reading every minute, so your own intervals for them can get `409`. Devices that you register are not simulated.

### Solar panels and batteries

Solar panels, inverters and home batteries send the same [readings](#energy-readings) as any other device. The type that you choose when you add the device says what they mean:

| Type | `deviceType` in `POST /api/v1/SmartDevices` | Its power and energy |
| --- | --- | --- |
| Solar panels | 4 | What the panels make |
| Solar inverter | 5 | What the inverter passes on from its panels |
| Home battery | 6 | What goes through the battery, in or out |

- Send production as a positive number. Power below 0 gets `400`.
- Use, costs, averages, peaks and the forecast leave these devices out. `GET /api/Energy/consumption` lists them in `production` and `batteries`, with the `energy` of each device in kWh.
- Production has no total, because an inverter passes on what its panels make. If both report, the same energy is in the list twice.
- A reading does not say whether a battery took power in or gave it back, so a battery that charges 1 kWh and gives it back shows 2 kWh. To see the two apart, add the battery as two devices, such as `battery-in` and `battery-out`, and send each direction with its own ID.

### Costs and days

`GET /api/Energy/cost` returns the total cost of a period, and in `dailyCosts` the energy and cost of each day with readings.

- Costs are the stored energy times the price in `EnergyPrice__PerKwh` that is set now, so the first price you set covers the whole history. A new price also changes the costs of earlier periods. [Load the new price](#configuration) after a change. Without a price, the report has the energy but no costs.
- The totals include electricity meters, which measure what your devices use a second time. `meterConsumption` and `meterCost` are their part, so subtract them to get what your devices used. [Solar panels, inverters and batteries](#solar-panels-and-batteries) are left out.
- Days run from midnight to midnight in the time zone that you name in `timeZone`, such as `Asia/Kolkata`, or UTC. A day when the clocks change has 23 or 25 hours. An unknown or empty name gets `400`. Old names such as `Asia/Calcutta`, which Chrome still uses, work too.
- `from` and `to` are moments. For whole local days, give them the offset of that zone, with `+` written as `%2B`: `from=2026-03-01T00:00%2B05:30`. The period can be at most 367 days long.

Earlier versions stored a cost with each reading. It stays in the database but is not used. New readings have none, so if you go back to an earlier version, it shows a cost of 0 for them.

### Keeping the history small

A meter that reports every minute adds about half a million readings a year. The API can combine old ones into hourly readings. It does so only if you ask for it, because the originals are deleted and cannot be brought back:

1. Set `EnergyRetention__RawReadingDays`, for example to `90`, and [load it](#configuration). After a while, for a long history some minutes, the log says `Energy retention dry run finished`, how many readings would be deleted, and how many would remain in their place. Nothing changes.
2. Make a backup, and check it while `DryRun` is still `true`. For SQLite, stop the API and copy the `.db` file, with its `-wal` file if there is one. For SQL Server, use `BACKUP DATABASE`.
3. Set `EnergyRetention__DryRun` to `false` and [load it](#configuration). The API works through one day of one device at a time, after each start and then once a day. You can stop it at any moment; it carries on after the next start. A month of ten meters that report every minute took under two minutes in our tests, and the API kept answering.

What changes for readings older than that many days:

- Measured intervals of a device that follow each other without a gap inside one hour (UTC) become one interval with their total energy. Voltage, current, frequency and power factor become averages. Legacy readings of one hour are added up too, and stay legacy.
- Only readings of the same device are combined, so use, production and batteries stay apart.
- Intervals that run into the next hour, and gaps, stay as they are. A device that leaves a gap between all its intervals therefore keeps every reading. To avoid that, start each interval at the end of the one before.
- Totals, cost, averages, peak hours and the forecast stay the same for periods that start and end at a full hour UTC. In another period, a combined reading counts at its start. That includes local days where the time zone is not a whole number of hours from UTC, as in India: up to half an hour of use moves to the day before or after.
- The use within an hour, and which minute drew the most, are gone.
- Sending an interval again that is part of a combined one gets `409` instead of `202`, and nothing is counted twice. A late interval for a gap is still accepted.

Emptying the setting stops this for the future, and a higher number keeps later readings longer; neither brings anything back.

To go back to the backup, first empty `EnergyRetention__RawReadingDays`. The API combines the old readings of every database that it opens while the setting is on, so it would do the same to your backup right after the start. Then stop the API, point `ConnectionStrings__DefaultConnection` to a **copy** of the backup and keep the original; on SQL Server, restore the backup. It has no readings from after you made it. The same applies to a copy that an upgrade made of a [SQLite file](#existing-sqlite-files).

The database does not get smaller by itself, but new readings reuse the space. To give it back, stop the API and run `VACUUM` on a SQLite file, or `ALTER INDEX ALL ON EnergyConsumptions REBUILD` on SQL Server. [Why it works this way](docs/adr/ADR-004-energy-retention.md).

## Power rules

A rule creates an alert when a device was measured below or above a limit for some minutes. Add one with `POST /api/Automation/rules`:

```json
{
  "name": "Washing machine is done",
  "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 5, "minutes": 3 }
}
```

- `comparison` is `below` or `above`, `watts` is 0 to 100,000 and `minutes` is 1 to 1440. Anything else gets `400`, and so does an unknown field.
- The device must be one that you registered; the demo devices of Development get `400`, because their readings are simulated.
- Only [measured intervals](#energy-readings) count. `powerConsumption` alone does not say how long the power lasted.
- The intervals must follow each other, with at most 5 seconds between them, and cover all the minutes. After a longer gap the minutes start again.
- An interval counts until 5 minutes after its end, so send it right away. A device that reports every minute gets its alert within about 30 seconds of the last minute; one that reports every 15 minutes gets it after its next report. A device that reports only changes must also send an interval while nothing changes.
- The power may have crossed the limit up to an hour before those minutes. A device can therefore collect intervals and send them together, but the limit must still be met in the last five minutes that it sends: if the machine stopped and runs again by then, that stop gets no alert. A device that sends less than about once an hour may also get none.
- An interval has one average, which hides shorter peaks. Send short intervals if peaks matter.
- A rule runs once for each crossing. It runs again only after an interval on the other side of the limit, so a washing machine that never ran is never "done". Turning a rule on, changing its trigger or registering its deleted device again starts this again. Only intervals that begin after that count as the other side, so if the machine stops during the first interval, that stop gets no alert.
- Rules that earlier versions saved as text are kept with `isRunnable: false` and never run. Set a `trigger` to use one.

## Dependency services and containers

Docker Desktop must be running. Copy [.env.example](.env.example) to a local `.env`, replace placeholders, and ensure SQL/Redis credentials and connection strings agree. `ASPNETCORE_ENVIRONMENT` in `.env` starts as `Development`, which seeds the public demo account; set it to `Production` and supply `InitialAdmin__Password` for anything you keep. Container DNS names in `.env` are for the Compose network, not a host `dotnet run` process. [docker-compose.yml](docker-compose.yml) selects SQL Server.

```sh
docker compose config --quiet
docker compose up -d --build
docker compose ps
docker compose logs -f nexushome-app
docker compose down
```

The API is available on host port 5000, with SQL Server on 1433 and Redis on 6379. These three are published only on this computer (on Linux, this needs Docker Engine 28 or later); to reach the API from other devices, put a reverse proxy with TLS in front of it. MQTT on 1883 and MQTT WebSockets on 9001 are published on all interfaces so that devices can connect. The broker mounts [Configuration/mosquitto.conf](Configuration/mosquitto.conf); it refuses clients without a [login](#mqtt-logins), and its traffic is not encrypted, so keep it on a trusted network. Docker volumes preserve the database, the broker's data and application data. The API logs to the console only: `docker compose logs nexushome-app` shows them until the container is removed. Avoid `down -v` or global pruning as troubleshooting shortcuts.

The API sees a reverse proxy on this computer as the gateway of the Compose network, `172.30.37.1`, and trusts it. The proxy must set `X-Forwarded-For` and `X-Forwarded-Proto`; otherwise the refresh cookie is not marked `Secure` and all clients share one allowance of sign-in attempts. If the proxy runs elsewhere, for example in a container, set `ForwardedHeaders__TrustedProxies` in `.env` to its address. Do not publish port 5000 on other interfaces while the gateway is trusted, because Docker may show every client as the gateway. If the Compose network is older than this fixed address, run `docker compose down` once; it keeps the volumes.

[Dockerfile](Dockerfile) builds the API with the [web client](#web-client), includes `curl` for its `/health/live` probe, and runs as a non-root user on port 8080 with writable paths under `/app`. To build the image alone:

```sh
docker build -t nexushome-iot:dev -f Dockerfile .
```

### Upgrading and going back

Compose always builds the image as `nexushome-iot:latest`, so keep the current one under another name first, and [back up the database](https://learn.microsoft.com/sql/linux/tutorial-restore-backup-in-sql-server-container):

```sh
docker tag nexushome-iot:latest nexushome-iot:previous
docker compose up -d --build
```

To go back to the previous image with the same data:

```sh
docker tag nexushome-iot:previous nexushome-iot:latest
docker compose up -d --no-build
```

### MQTT logins

`MqttBroker__Username` and `MqttBroker__Password` in `.env` are the API's own login. Compose gives them to both the API and the broker, which will not start while either is empty or the password is still a `CHANGE_ME` value. After changing the password, start the stack again with the same `docker compose` command as before. In production that includes both `-f` files; without them Compose publishes the broker port again.

Give every device its own login, named exactly like the device's identifier in the API. The first command asks for a password:

```sh
docker compose exec mqtt-broker mosquitto_passwd /mosquitto/data/passwords lamp-1
docker compose restart mqtt-broker
```

To remove one, use `mosquitto_passwd -D` with the same file and name, then restart the broker. Do the same for the old name after changing `MqttBroker__Username`.

A device's login can publish only that device's [telemetry and status](docs/ARCHITECTURE.md#mqtt-topics) and read only its commands. The API's login can use every `nexushome/` topic, so give it to nobody else. For a gateway that speaks for several devices, or an identifier with a colon, which a login cannot have, add the login's rights to [mosquitto.acl](Configuration/mosquitto.acl) and restart the broker:

```text
user gateway-1
topic write nexushome/devices/aa:bb:cc/telemetry
topic write nexushome/devices/aa:bb:cc/status
topic read nexushome/devices/aa:bb:cc/cmd
```

With your own broker, set up the same rights there. The API cannot tell who sent a message; it trusts the identifier in the topic.

The [production overlay](docker-compose.prod.yml) publishes no broker port, so only containers on the Compose network can connect. Before you publish one for real devices, add a TLS listener to [mosquitto.conf](Configuration/mosquitto.conf).

## Web client

The API serves the web client, so there is nothing else to run or deploy: open the API's own address, such as [localhost:5000](http://localhost:5000), and sign in. `dotnet run` in Development, `dotnet publish` and the Docker image all include it. A `GET` address without a file extension opens a page of the client, unless it starts with `/api`, `/hubs`, `/health` or `/swagger`.

Reach it over HTTPS from other devices, through the reverse proxy that you need for the API anyway. It must pass every path to the API, including WebSockets on `/hubs`, and keep its address at the root of a host name. Over plain HTTP, browsers other than on localhost cannot coordinate tabs, so opening several at once can sign you out.

The access token stays in memory. A reload signs in again with the `nexushome-refresh` cookie, which works only when the API serves the client.

To work on the client with live reload, start the API on port 5000 and then the client's own server on [localhost:5179](http://localhost:5179):

```sh
dotnet watch --project NexusHome.Web/NexusHome.Web.csproj
```

It reads the API's address from [appsettings.DevServer.json](NexusHome.Web/wwwroot/appsettings.DevServer.json), and in Development the API permits port 5179 by default. There, a reload asks you to sign in again. `ApiBaseUrl` is public: never put a secret in the client's settings.

The [browser tests](Tests/Browser/WebClientTests.cs) need Google Chrome. They start the built API themselves, with demo data in a temporary SQLite file, and CI keeps their screenshots with the test results:

```sh
dotnet test --filter Category=Browser
```

## Containers and hosting

Docker Compose is the supported way to host the API. CI starts it in Production, takes it down, starts it again and checks that the data is still there. The [production overlay](docker-compose.prod.yml) closes the ports of SQL Server, Redis and the broker, and limits resources. It needs the image to exist, and a licence for SQL Server Standard; CI checks its configuration but does not start it. There are no templates for cloud platforms; on one, run the [Dockerfile](Dockerfile) image with an external SQL Server, probe `/health/ready`, and set secrets in the platform's own settings.

See [troubleshooting](docs/TROUBLESHOOTING.md) for failed probes, credentials, and connection diagnostics; preserve data volumes while investigating.

# Changelog

All notable changes to the NexusHome IoT Platform project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Before you upgrade
- Back up the database. SQL Server and SQLite databases are upgraded at the first start; a SQLite file is copied first. See [database provisioning](SETUP.md#database-provisioning)
- Everyone signs in again. Accounts with the role User can no longer add, edit or delete devices, or change rules
- Devices that send only their current power stop adding energy to reports until they send measured intervals. See [energy readings](SETUP.md#energy-readings)
- Devices that were switched off through `/api/Device` in earlier versions look deleted, because both used one field. Register them again to get them back with their history
- `GET /api/v1/SmartDevices` returns an object with `items`, not an array. Both `toggle` routes send `on` or `off` instead of `toggle`
- `GET /api/Energy/cost` returns no costs until you set a price, `date` as a plain date, and at most 367 days. `suggestions`, `averageCostPerKwh` and `costEstimate` in the history of a device are gone
- Devices receive commands on `nexushome/devices/{id}/cmd` instead of `nexushome/commands/{id}`. With the Compose broker, each device needs a login named like its identifier. See [MQTT topics](docs/ARCHITECTURE.md#mqtt-topics)
- Rules saved as text by earlier versions are kept but never run. Give them a `trigger`, or delete them
- An older Compose network may need one `docker compose down` before the start. The volumes stay

### Added
- The API serves a new web client with sign-in, devices, energy, rules, alerts and an account page. It shows only stored data, on phones and computers, in light and dark ([#42](https://github.com/aaron-seq/NexusHome_IoT/issues/42))
- `docker compose -f demo/compose.yml up --build` starts a demo with five simulated devices that report over MQTT ([#61](https://github.com/aaron-seq/NexusHome_IoT/issues/61))
- An alert when a device stops reporting, at `/api/v1/Alerts` and live on `/hubs/notifications` ([#94](https://github.com/aaron-seq/NexusHome_IoT/issues/94))
- Devices report telemetry and their on/off state over MQTT, and clients hear about it live on `/hubs/deviceStatus` ([#60](https://github.com/aaron-seq/NexusHome_IoT/issues/60))
- Power rules create an alert, for example when the washing machine stays below 5 watts for 3 minutes ([#95](https://github.com/aaron-seq/NexusHome_IoT/issues/95))
- Administrators can add, disable and enable household accounts and change their role, at `/api/v1/Accounts` ([#96](https://github.com/aaron-seq/NexusHome_IoT/issues/96))
- Costs use your own price and currency, `EnergyPrice__PerKwh` and `EnergyPrice__Currency`. Without them no cost is shown ([#108](https://github.com/aaron-seq/NexusHome_IoT/issues/108))
- Days in energy reports start at midnight where you are. `/api/Energy/cost` takes a `timeZone` ([#109](https://github.com/aaron-seq/NexusHome_IoT/issues/109))
- Refresh tokens, sign-out, and limits on sign-in attempts for each address and account ([#37](https://github.com/aaron-seq/NexusHome_IoT/issues/37))
- `POST /api/v1/Auth/change-password` ([#69](https://github.com/aaron-seq/NexusHome_IoT/issues/69))
- `/api/v1/SmartDevices` has pages, a category filter, `POST …/commands` and `POST …/telemetry`. Deleting a device that is online needs `forceDelete=true` ([#35](https://github.com/aaron-seq/NexusHome_IoT/issues/35))
- Telemetry can carry a measured interval, and energy reports read by an index on time ([#44](https://github.com/aaron-seq/NexusHome_IoT/issues/44), [#46](https://github.com/aaron-seq/NexusHome_IoT/issues/46))
- SQLite databases are upgraded at the start, after a copy is made. `/health/ready` answers `503` while migrations are missing ([#40](https://github.com/aaron-seq/NexusHome_IoT/issues/40))
- Old energy readings can be combined into hourly ones to keep the database small. This is off until you set `EnergyRetention__RawReadingDays`, and then only logs what it would do. See [keeping the history small](SETUP.md#keeping-the-history-small) ([#50](https://github.com/aaron-seq/NexusHome_IoT/issues/50))
- Dev container, and a workflow that runs the README quickstart on Linux and Windows and starts the Compose stack in Production
- Issue forms, a pull request template and release note categories

### Fixed
- Energy and cost come from measured intervals. Each report counted as a full hour, so a device that reported every minute showed 60 times its use ([#44](https://github.com/aaron-seq/NexusHome_IoT/issues/44))
- New devices start switched off, and need no manufacturer. They counted as on before they had ever reported
- Turning a device off no longer hides it, and `/api/Device` no longer lists deleted devices ([#93](https://github.com/aaron-seq/NexusHome_IoT/issues/93))
- Switching a device answers `503` and stores nothing unless the MQTT broker confirms within 5 seconds ([#35](https://github.com/aaron-seq/NexusHome_IoT/issues/35), [#93](https://github.com/aaron-seq/NexusHome_IoT/issues/93))
- Devices show as offline when their last report is older than `DeviceConfiguration__MaxOfflineTimeMinutes`, 5 minutes by default. They stayed online forever ([#49](https://github.com/aaron-seq/NexusHome_IoT/issues/49))
- The energy optimization worker follows `EnergyOptimization__OptimizationIntervalMinutes` and `EnableAutomaticOptimization`; it ignored both ([#48](https://github.com/aaron-seq/NexusHome_IoT/issues/48))
- Simulated energy readings are written only in Development, and only for the demo devices ([#67](https://github.com/aaron-seq/NexusHome_IoT/issues/67))
- Energy reports leave out a reading that starts exactly at the end of the period, and small costs are no longer stored as 0 ([#44](https://github.com/aaron-seq/NexusHome_IoT/issues/44))
- `Cors__AllowedOrigins` works as one comma-separated value. Outside Development, localhost is no longer allowed unless you list it
- SQLite without a connection string keeps its data in `nexushome.db`. Outside Development it was lost
- Docker waits 10 minutes for a database upgrade before it calls the container unhealthy
- Times in responses end in `Z`. Electrical values too large for their columns get `400`
- A device that is deleted during a request gives `409` instead of `500`
- The web client opens its dashboard. It stopped with an error on every page, because two pages used the address `/`
- Registering a device returns `201` with a working `Location` header instead of `500` after saving the row ([#53](https://github.com/aaron-seq/NexusHome_IoT/issues/53))
- Without an MQTT broker, `POST /api/v1/SmartDevices` succeeds and its `toggle` route returns `503`; both returned `500` ([#54](https://github.com/aaron-seq/NexusHome_IoT/issues/54))
- `InitialAdmin__*` settings create the first administrator on an empty database, so a new Production deployment can be signed in to ([#55](https://github.com/aaron-seq/NexusHome_IoT/issues/55))
- `GET /api/Energy/cost` returns `200` instead of `500` when the readings in the period add up to zero
- Demo devices and energy readings are seeded only in Development. The demo rules are gone, because they could not run. Databases created earlier in other environments keep the demo rows they already have
- Docker Compose uses the `ASPNETCORE_ENVIRONMENT` set in `.env`; the override file always forced Development
- Device identifiers containing `+` or `#` are rejected with `400`, because MQTT cannot publish to them
- Shutting down no longer waits for a pending MQTT connection attempt
- Registering a device sets its ID, owner, and created and updated times on the server, and does not store linked records
- An error while saving a new device returns `500` unless the identifier is taken. It was reported as a `409` duplicate

### Security
- Signing out, a new password, a new role or disabling an account counts from the next request ([#37](https://github.com/aaron-seq/NexusHome_IoT/issues/37), [#96](https://github.com/aaron-seq/NexusHome_IoT/issues/96))
- With the Compose broker, a device's login can use only the topics of that device, and messages up to 64 KB. Any login could read and publish every topic ([#60](https://github.com/aaron-seq/NexusHome_IoT/issues/60))
- A new password also closes the live connections of your other sign-ins
- Behind a trusted TLS proxy, the API tells browsers to use only HTTPS for its host name, for 30 days
- `InitialAdmin__Password` over 72 bytes is refused, because BCrypt ignores the rest
- Access tokens last 15 minutes outside Development. They lasted a day
- Request limits count for each client address. `ForwardedHeaders__TrustedProxies` names the proxies whose headers are used
- Outside Development, the web server no longer logs a line for every request
- Every endpoint except login, the health probes and Swagger (Development only) requires a signed-in user. The device and prediction routes under `/api/v1/SmartDevices` and `/api/Prediction`, and the `/hubs/deviceStatus` hub, accepted anonymous requests
- Development without a signing key uses a random one per start instead of a constant from the source code
- JWT signing keys that this repository has published as defaults or examples are refused. A deployment that uses one must set a new key; existing tokens stop working
- Docker Compose publishes the API, SQL Server and Redis only on this computer
- `MqttBroker__UseTls` encrypts the broker connection. It was ignored before, so credentials were sent in plain text
- The Compose MQTT broker needs a login, and the production overlay no longer publishes its ports. Set `MqttBroker__Username` and a private `MqttBroker__Password` in `.env` before upgrading, or the stack will not start. Existing devices need a login to reconnect; see [MQTT logins](SETUP.md#mqtt-logins)

### Changed
- `PUT /api/v1/SmartDevices/{id}` replaces description and maximum power too, so leaving them out clears them. It ignores fields that it does not replace
- `averageConsumption` and `peakConsumption` are kWh per measured hour, and missing without measured intervals
- The forecast averages the energy of well-measured devices by UTC hour. It says `hasSufficientData: false` when there is too little history, and `confidenceLevel`, `lowerBound` and `upperBound` are gone ([#47](https://github.com/aaron-seq/NexusHome_IoT/issues/47))
- The API adds a random part to `MqttBroker__ClientId`, unless `MqttBroker__CleanSession` is `false`. The `MqttBroker__Topics` settings are gone
- User names ignore case when signing in
- The API does not start if `JwtAuthentication__ExpirationMinutes` is below 1
- `GET /api/Energy/cost` adds up readings in the database ([#45](https://github.com/aaron-seq/NexusHome_IoT/issues/45))
- The API, tests and web client run on .NET 10 LTS (10.0.16), supported until 14 November 2028. Support for .NET 8 ended on 10 November 2026. Building needs the .NET 10 SDK, which `global.json` selects. Container images are based on Ubuntu instead of Debian. The database schema is unchanged; see [Upgrading and going back](SETUP.md#upgrading-and-going-back) ([#41](https://github.com/aaron-seq/NexusHome_IoT/issues/41))
- The README states which features are real, simulated or placeholders ([#56](https://github.com/aaron-seq/NexusHome_IoT/issues/56))
- Prediction responses include `"method": "heuristic"`
- `SECURITY.md` and `.env.example` list only controls and settings that exist

### Removed
- The ML.NET package and a second prediction service that nothing used ([#36](https://github.com/aaron-seq/NexusHome_IoT/issues/36))
- Savings that were a fixed share of the cost, in reports and logs ([#108](https://github.com/aaron-seq/NexusHome_IoT/issues/108))
- Weather and price providers with fixed values, the `WeatherApi` settings, and two background workers that did nothing
- Email, SMS and push methods that reported success and sent nothing ([#94](https://github.com/aaron-seq/NexusHome_IoT/issues/94))
- Log file settings that did nothing. The API logs to the console ([#97](https://github.com/aaron-seq/NexusHome_IoT/issues/97))
- `NexusHome.WebApp`, `NexusHome.DeviceSimulator`, the Render, Railway and Vercel templates, and other code that nothing used ([#38](https://github.com/aaron-seq/NexusHome_IoT/issues/38), [#39](https://github.com/aaron-seq/NexusHome_IoT/issues/39), [#43](https://github.com/aaron-seq/NexusHome_IoT/issues/43))
- Settings that no code read: six of `MqttBroker`, three of `DeviceConfiguration`, `SecuritySettings`, `Notifications`, `HealthChecks`, `Performance`, `Features`, `PredictiveMaintenance` and `ConnectionStrings:InfluxDB`

### Corrections (2026-12-22)

The 2.1.0 notes below describe features that were not in the code. They are kept as written, with these corrections:

- **Predictive maintenance:** predictions were random numbers. The ML.NET trainer was never started
- **Energy optimisation:** savings were fixed values, and plans did nothing
- **Anomaly detection and load forecasting:** detection always reported no anomalies, and the forecast is an average scaled by time of day
- **Matter:** commissioning and device commands were stubs
- **Real-time monitoring via SignalR:** clients can connect to the hubs, but nothing sends messages to them
- **Grafana and Prometheus:** neither was integrated
- **TLS/SSL for all communications:** the containers serve plain HTTP, and the MQTT setting had no effect
- **JWT token rotation and device certificate authentication:** neither was implemented
- **Rate limiting:** the default is 1,000 requests per 60 seconds, not 100 per minute

---

## [2.1.0] - 2025-11-08

### Added
- Real-time device monitoring via SignalR WebSocket connections
- AI-powered predictive maintenance using ML.NET
- Energy optimization algorithms based on usage patterns
- Anomaly detection for unusual device behavior
- Load forecasting capabilities
- Matter protocol support for universal IoT connectivity
- Advanced data visualization with Grafana integration
- Prometheus metrics collection
- Docker Compose orchestration for easy deployment
- Comprehensive API documentation with OpenAPI/Swagger
- Health check endpoints for monitoring
- Redis caching layer for performance optimization

### Changed
- Upgraded to .NET 8.0 LTS framework
- Enhanced Entity Framework Core to version 8.0
- Improved authentication with JWT token rotation
- Optimized database queries with better indexing
- Refactored services for better maintainability

### Fixed
- SQL injection vulnerabilities through parameterized queries
- Memory leaks in SignalR hub connections
- Race conditions in device state updates
- MQTT connection stability issues

### Security
- Implemented JWT-based authentication
- Added role-based access control (RBAC)
- Enhanced CORS policy configuration
- Implemented rate limiting (100 requests/minute)
- Added device certificate authentication
- Enabled TLS/SSL for all communications

---

## [2.0.0] - 2025-08-15

### Added
- Initial public release
- Multi-protocol device support (MQTT, HTTP, CoAP)
- Basic energy consumption tracking
- Room-based device organization
- Simple automation rules engine
- SQL Server database integration
- Basic web dashboard
- RESTful API endpoints

### Changed
- Migrated from .NET 6 to .NET 7
- Redesigned database schema for better performance
- Improved error handling and logging

### Deprecated
- Legacy API v1 endpoints (will be removed in v3.0.0)

---

## [1.5.0] - 2025-05-20

### Added
- MQTT broker integration
- Device discovery functionality
- Basic telemetry data collection
- Simple authentication system

### Changed
- Updated UI design
- Improved API response times

### Fixed
- Device connection timeouts
- Data synchronization issues

---

## [1.0.0] - 2025-02-10

### Added
- Initial release of NexusHome IoT Platform
- Basic device management
- Energy monitoring capabilities
- Simple web interface
- PostgreSQL database support
- Basic API endpoints

---

## Types of Changes

- **Added** for new features
- **Changed** for changes in existing functionality
- **Deprecated** for soon-to-be removed features
- **Removed** for now removed features
- **Fixed** for any bug fixes
- **Security** in case of vulnerabilities

---

## Versioning Policy

We follow Semantic Versioning (SemVer):

- **MAJOR** version for incompatible API changes
- **MINOR** version for backwards-compatible functionality additions
- **PATCH** version for backwards-compatible bug fixes

Example: v2.1.0
- 2 = Major version
- 1 = Minor version
- 0 = Patch version

---

## Release Notes

For detailed release notes and migration guides, please visit:
- [GitHub Releases](https://github.com/aaron-seq/NexusHome_IoT/releases)
- [Documentation](https://github.com/aaron-seq/NexusHome_IoT/tree/main/docs)

---

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for information on how to contribute to this project.

---

[Unreleased]: https://github.com/aaron-seq/NexusHome_IoT/compare/v2.1.0...HEAD
[2.1.0]: https://github.com/aaron-seq/NexusHome_IoT/compare/v2.0.0...v2.1.0
[2.0.0]: https://github.com/aaron-seq/NexusHome_IoT/compare/v1.5.0...v2.0.0
[1.5.0]: https://github.com/aaron-seq/NexusHome_IoT/compare/v1.0.0...v1.5.0
[1.0.0]: https://github.com/aaron-seq/NexusHome_IoT/releases/tag/v1.0.0

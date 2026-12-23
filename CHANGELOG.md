# Changelog

All notable changes to the NexusHome IoT Platform project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- Dev container, and a workflow that runs the README quickstart on Linux and Windows and starts the Compose stack in Production
- Issue forms, a pull request template and release note categories

### Fixed
- The web client opens its dashboard. It stopped with an error on every page, because two pages used the address `/`
- Registering a device returns `201` with a working `Location` header instead of `500` after saving the row ([#53](https://github.com/aaron-seq/NexusHome_IoT/issues/53))
- Without an MQTT broker, `POST /api/v1/SmartDevices` succeeds and its `toggle` route returns `503`; both returned `500` ([#54](https://github.com/aaron-seq/NexusHome_IoT/issues/54))
- `InitialAdmin__*` settings create the first administrator on an empty database, so a new Production deployment can be signed in to ([#55](https://github.com/aaron-seq/NexusHome_IoT/issues/55))
- `GET /api/Energy/cost` returns `200` instead of `500` when the readings in the period add up to zero
- New simulated energy readings have a cost in Development, at $0.12 per kWh. The cost report showed $0 for the demo devices
- Demo devices, energy readings and rules are seeded only in Development. Databases created earlier in other environments keep the demo rows they already have
- Docker Compose uses the `ASPNETCORE_ENVIRONMENT` set in `.env`; the override file always forced Development
- Device identifiers containing `+` or `#` are rejected with `400`, because MQTT cannot publish to them
- Shutting down no longer waits for a pending MQTT connection attempt
- Registering a device sets its ID, owner, and created and updated times on the server, and does not store linked records
- An error while saving a new device returns `500` unless the identifier is taken. It was reported as a `409` duplicate

### Security
- Every endpoint except login, the health probes and Swagger (Development only) requires a signed-in user. The device and prediction routes under `/api/v1/SmartDevices` and `/api/Prediction`, and the `/hubs/deviceStatus` hub, accepted anonymous requests
- Development without a signing key uses a random one per start instead of a constant from the source code
- JWT signing keys that this repository has published as defaults or examples are refused. A deployment that uses one must set a new key; existing tokens stop working
- Docker Compose publishes the API, SQL Server and Redis only on this computer
- `MqttBroker__UseTls` encrypts the broker connection. It was ignored before, so credentials were sent in plain text
- The Compose MQTT broker needs a login, and the production overlay no longer publishes its ports. Set `MqttBroker__Username` and a private `MqttBroker__Password` in `.env` before upgrading, or the stack will not start. Existing devices need a login to reconnect; see [MQTT logins](SETUP.md#mqtt-logins)

### Changed
- The API, tests and web client run on .NET 10 LTS (10.0.16), supported until 14 November 2028. Support for .NET 8 ended on 10 November 2026. Building needs the .NET 10 SDK, which `global.json` selects. Container images are based on Ubuntu instead of Debian. The database schema is unchanged; see [Upgrading and going back](SETUP.md#upgrading-and-going-back) ([#41](https://github.com/aaron-seq/NexusHome_IoT/issues/41))
- The README states which features are real, simulated or placeholders ([#56](https://github.com/aaron-seq/NexusHome_IoT/issues/56))
- Prediction responses include `"method": "heuristic"`
- `SECURITY.md` and `.env.example` list only controls and settings that exist

### Removed
- Settings that no code read: `SecuritySettings`, `Notifications`, `HealthChecks`, `Performance`, `Features`, `PredictiveMaintenance` and `ConnectionStrings:InfluxDB`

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

# Security Policy

## Supported versions

There are no tagged releases yet. Fixes go to the `main` branch only.

## Reporting a Vulnerability

The NexusHome IoT team takes security vulnerabilities seriously. We appreciate your efforts to responsibly disclose your findings.

### How to Report

Please report security vulnerabilities by emailing **security@nexushome.tech** or directly to **aaron-seq@users.noreply.github.com**

**Do not** report security vulnerabilities through public GitHub issues, discussions, or pull requests.

### What to Include

To help us triage and fix the issue quickly, please include:

- Type of vulnerability (e.g., SQL injection, XSS, authentication bypass)
- Full paths of source file(s) related to the vulnerability
- Location of the affected source code (tag/branch/commit or direct URL)
- Step-by-step instructions to reproduce the issue
- Proof-of-concept or exploit code (if possible)
- Impact of the issue, including how an attacker might exploit it

### Response Timeline

- **Initial Response**: Within 48 hours of report
- **Confirmation**: Within 5 business days
- **Fix Release**: Depends on severity
  - Critical: Within 7 days
  - High: Within 14 days
  - Medium: Within 30 days
  - Low: Next scheduled release

### What to Expect

1. **Acknowledgment**: We will acknowledge receipt of your vulnerability report
2. **Investigation**: We will investigate and confirm the vulnerability
3. **Updates**: We will keep you informed about our progress
4. **Fix**: We will develop and test a fix
5. **Release**: We will release the fix and publicly disclose the vulnerability
6. **Credit**: We will credit you in our security advisories (unless you prefer to remain anonymous)

## Running it safely

NexusHome is a learning project and has had no independent security review. Keep it on a trusted network and do not expose it to the internet.

- **Signing key:** outside Development the API refuses to start without a `JwtAuthentication__SecretKey` of at least 32 characters. Generate a random one and keep it out of source control.
- **First administrator:** set `InitialAdmin__Password` for the first start and remove it after signing in. See [SETUP.md](SETUP.md#first-administrator).
- **Demo account:** Development creates a public `admin` account. Never make a Development instance reachable by others.
- **MQTT broker:** the supplied [mosquitto.conf](Configuration/mosquitto.conf) refuses clients without a login and lets each device use only its own topics, but traffic is not encrypted. Give each device its own [login](SETUP.md#mqtt-logins) and keep the broker on a trusted network.
- **HTTPS:** terminate TLS at a reverse proxy that sets `X-Forwarded-For` and `X-Forwarded-Proto`, and list it in `ForwardedHeaders__TrustedProxies` unless it runs on [the same computer](SETUP.md#dependency-services-and-containers); or keep `Security__UseHttpsRedirection` on and configure a certificate.

## Controls in place

- Passwords are hashed with BCrypt, and access tokens are signed JWTs that last 15 minutes (60 in Development).
- Refresh tokens are random, stored only as a hash and kept in an `HttpOnly`, `SameSite=Strict` cookie, which is also `Secure` over HTTPS. Each works once; using a replaced one ends the sign-in.
- Every request checks its sign-in in the database, so signing out, changing the password, disabling an account and changing its role count at once. Disabling an account also closes its live connections, and changing the password closes those of the user's other sign-ins. After signing out, live connections close when their access token expires; with several API instances, that also applies to a disabled account and a changed password.
- Only an administrator can add, edit or delete devices, send commands other than on and off, change rules and manage accounts. See [household accounts](SETUP.md#household-accounts).
- Every endpoint except login, refresh, sign-out, the health probes and Swagger (Development only) requires a signed-in user.
- API controllers are rate limited, by default to 1,000 requests per 60 seconds for each client address. Signing in, refreshing and changing a password have their own limits per client address and per account.
- CI fails on NuGet packages with known moderate, high or critical vulnerabilities and scans the repository with Trivy.
- GitHub secret scanning and push protection are on for this repository.

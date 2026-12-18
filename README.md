# Bloodrusher

Bloodrusher is a Minecraft Java 1.21.4 network with a Windows launcher, a Fabric client authentication mod and a Paper authentication plugin.

## Components

- **BloodrusherLauncher** — Windows x64 WPF launcher on .NET 8. Handles Bloodrusher ID registration/login, player profiles, one-time game tickets and Minecraft startup.
- **BloodrusherInstaller** — standalone Windows setup wizard. Installs the launcher, Minecraft 1.21.4, Fabric and the required client mods.
- **FabricAuthMod** — client-side Fabric mod. Sends the launcher's one-time ticket to the Paper server over the `bloodrusher:auth` plugin message channel.
- **BloodrusherAuthPlugin 0.3.0** — Paper 1.21.4 plugin. Hosts the Bloodrusher ID HTTP API, persists accounts and profiles in SQLite, issues one-time tickets and validates them locally when a player joins.

## Authentication architecture

The HTTP API runs inside the Paper plugin process. A separate ASP.NET API process is not required for the current plugin version.

The launcher connects to:

- `http://5.231.75.24:25998/health` — API health check.
- `POST /api/auth/register` — create a Bloodrusher ID.
- `POST /api/auth/login` — sign in.
- `POST /api/auth/logout` — revoke the current session.
- `GET /api/profiles` — list account profiles.
- `POST /api/profiles` — create a player profile.
- `POST /api/tickets` — issue a short-lived, one-use game ticket.

The plugin stores data in `plugins/BloodrusherAuth/bloodrusher.db`. Preserve this file when updating the plugin; it contains the accounts and player profiles.

Passwords are hashed with PBKDF2-HMAC-SHA256 using a separate random salt per account. Session tokens and game tickets are stored as SHA-256 hashes. The HTTP API applies a per-IP limit to registration and login requests.

## Server installation

1. Put `BloodrusherAuthPlugin-0.3.0.jar` into the Paper server's `plugins/` directory.
2. Start Paper once so the plugin creates its configuration and SQLite database.
3. Open `plugins/BloodrusherAuth/config.yml` and set `api.port` to the HTTP port allocated to this server in the hosting panel. The default is `25998`.
4. Restart Paper and check the console for the message that the Bloodrusher ID API is listening.
5. Check `http://5.231.75.24:25998/health` in a browser. It should return JSON with status `ok`.

The listener binds to `0.0.0.0` by default. The port must be allocated/routed by the hosting provider and must not be used by another process.

## Client requirements

- Windows 10/11 x64.
- Minecraft Java 1.21.4 with Fabric.
- Internet access for installation and account authentication.
- Paper server configured for the Bloodrusher authentication flow.

## Security warning

The embedded API currently uses plain HTTP. Use test credentials only until the service is protected by HTTPS through a trusted TLS reverse proxy or hosting feature. Do not use real or reused passwords over public unencrypted HTTP.

## Legacy API source

The `BloodrusherApi/` folder contains the previous standalone ASP.NET implementation kept for reference. It is not part of the current distribution and should not be deployed alongside BloodrusherAuthPlugin 0.3.0.

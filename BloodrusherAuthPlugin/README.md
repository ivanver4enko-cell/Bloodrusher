# BloodrusherAuth 0.3.0

Paper 1.21.4 plugin that hosts the Bloodrusher ID HTTP API directly inside the Minecraft server.

The plugin provides:
- Bloodrusher ID registration and login.
- PBKDF2-HMAC-SHA256 password hashing with a unique random salt per account.
- Persistent account sessions and player profiles.
- Short-lived, one-use launcher tickets.
- Local ticket verification when the Fabric client mod joins the Paper server.
- SQLite storage in this plugin's data directory.

## Installation

1. Copy `BloodrusherAuthPlugin-0.3.0.jar` into the server's `plugins/` folder.
2. Start or restart Paper once.
3. Open `plugins/BloodrusherAuth/config.yml`.
4. Confirm `api.port` matches the HTTP port assigned to the server by the hosting panel. The default is `25998`.
5. Restart Paper.

The plugin creates `plugins/BloodrusherAuth/bloodrusher.db` automatically. Keep this file when updating the plugin: it contains all account and profile data.

## API routes

- `GET /health`
- `POST /api/auth/register`
- `POST /api/auth/login`
- `POST /api/auth/logout`
- `GET /api/profiles`
- `POST /api/profiles`
- `POST /api/tickets`

The launcher continues to use the same API paths and server address. The separate ASP.NET API process and shared server key are no longer required for this plugin version.

## Important security note

The embedded listener speaks plain HTTP. Use test credentials only until HTTPS is provided by a trusted TLS reverse proxy or hosting feature. Do not expose real account passwords over public unencrypted HTTP.

The API binds to `0.0.0.0` by default so the hosting network can reach the assigned port. The listener runs in the Paper process; when the Minecraft server stops, the API stops too.

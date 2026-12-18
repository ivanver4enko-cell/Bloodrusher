# BloodrusherAuth 0.1.0

Prototype authentication gate for **Paper 1.21.4 / Java 21**.

The plugin hides and freezes a player as soon as they join. It only releases them after receiving a valid one-time token on the custom plugin-message channel:

- Channel: `bloodrusher:auth`
- Payload: UTF-8 bytes containing `BR1:<token>`
- Token: 32 random bytes encoded as Base64 URL-safe text (43 characters)
- Tokens are bound to a Minecraft nickname, expire, and are consumed on the first attempt.

## Build

From this directory:

```bash
mvn -B clean package
```

The output is `target/BloodrusherAuthPlugin-0.1.0.jar`.

## Install

1. Stop the Paper server.
2. Copy the JAR into the server's `plugins` directory.
3. Start the server once.
4. In the server console, issue a token:

```text
brauth issue YourMinecraftNickname
```

The command prints a one-time token. It is valid for 120 seconds by default and is bound to the exact Minecraft nickname (case-insensitive). You can override the lifetime, for example:

```text
brauth issue YourMinecraftNickname 180
```

5. The client-side Bloodrusher Fabric mod must send the bytes `BR1:<token>` on channel `bloodrusher:auth` immediately after joining.

Useful commands:

- `/brauth issue <nickname> [seconds]`
- `/brauth revoke <token>`
- `/brauth status`
- `/brauth reload`

## Important

This is an integration prototype, not final production authentication. It does not create Bloodrusher ID accounts or verify Microsoft accounts. Tokens are held in memory and disappear when the server restarts. A player without the client-side mod will be disconnected after the configured timeout.

For production, token issuance must come from the authenticated Bloodrusher API, using signed short-lived credentials and server-side replay protection. Do not put a permanent server secret in the launcher.

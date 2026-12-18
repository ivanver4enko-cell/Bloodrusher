# Bloodrusher API

ASP.NET Core 8 API with SQLite storage for Bloodrusher accounts, game profiles and one-use login tickets.

Endpoints:
- POST /api/auth/register
- POST /api/auth/login
- POST /api/auth/logout
- GET /api/profiles
- POST /api/profiles
- POST /api/tickets
- POST /internal/v1/tickets/consume (Paper plugin only)
- GET /health

Passwords are stored as PBKDF2-HMAC-SHA256 hashes with per-account salts. Access tokens and game tickets are stored only as SHA-256 hashes. A game ticket is short-lived, bound to one profile and nickname, and consumed once.

## Docker deployment

Generate a private key of at least 32 characters and use exactly the same value in the API environment and Paper plugin config:

```bash
openssl rand -hex 32
docker build -t bloodrusher-api .
docker run -d --name bloodrusher-api --restart unless-stopped \
  -p 25998:25998 \
  -e Bloodrusher__ServerKey="YOUR_RANDOM_64_HEX_CHARACTER_KEY" \
  -v bloodrusher-data:/app/data \
  bloodrusher-api
```

Open TCP port 25998 in the host firewall. SQLite is stored in the mounted data volume.

**Security:** this HTTP listener is for initial isolated testing only. Do not send real passwords over public HTTP. Before public registration, put the API behind an HTTPS reverse proxy with a valid certificate and change the launcher API URL to HTTPS. The server-to-server shared key must never be embedded in the launcher or Fabric mod.
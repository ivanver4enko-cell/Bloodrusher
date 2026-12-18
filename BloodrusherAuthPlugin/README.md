# BloodrusherAuth 0.2.0

Paper 1.21.4 authentication gate backed by Bloodrusher API.

1. Copy the JAR to `plugins/` and start Paper once.
2. Open `plugins/BloodrusherAuth/config.yml`.
3. Set `server-key` to the same random key used by the API in `Bloodrusher__ServerKey`.
4. Check `api-base-url` points to the API service on port 25998.
5. Restart Paper.

The plugin freezes and hides players on join, receives a one-time ticket on `bloodrusher:auth`, validates it through the API and only then releases the player. A missing, invalid, expired or reused ticket is rejected. It fails closed if the API or shared key is unavailable.

Do not expose real account registration over HTTP. Configure HTTPS at an upstream reverse proxy before production.
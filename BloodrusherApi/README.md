# Legacy standalone Bloodrusher API

**This project is retained for reference and is not used by the current Bloodrusher distribution.**

Starting with BloodrusherAuthPlugin 0.3.0, the Bloodrusher ID HTTP API runs directly inside the Paper plugin. The plugin also owns the SQLite account/profile database and validates one-use login tickets locally.

For current deployment instructions, use the BloodrusherAuthPlugin README:

https://github.com/ivanver4enko-cell/Bloodrusher/blob/main/BloodrusherAuthPlugin/README.md

Do not deploy this standalone API alongside BloodrusherAuthPlugin 0.3.0. Running both services against different SQLite databases would split account and profile state.

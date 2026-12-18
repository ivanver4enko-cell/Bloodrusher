# Bloodrusher Launcher

A minimal Windows x64 launcher for Minecraft Java 1.21.4 with Fabric Loader.

## Current scope
- Nickname input (offline session).
- Installs the Fabric profile and downloads Minecraft dependencies on first launch.
- Launches the installed Fabric profile.
- Does not bundle Mojang game files.
- Does not include Microsoft account authentication or automatic server connection.

## Requirements
- Windows 10/11 x64.
- A valid Minecraft Java Edition license.
- 64-bit Java 21 installed and available to the launcher.

## Build
GitHub Actions builds a self-contained .NET 8 Windows x64 executable on every push to main. The Minecraft game files and Java runtime are not bundled in the launcher.

## Important
Offline nickname mode is not account authentication. A server configured with `online-mode=false` cannot verify that a connecting player owns the supplied nickname. Use this mode only on servers where that trade-off is intentional.
# Bloodrusher Launcher

A minimal Windows x64 launcher for Minecraft Java 1.21.4 with Fabric Loader.

## Current scope
- Nickname-only offline session using CmlLib's `MSession.CreateOfflineSession`.
- No Microsoft account sign-in or Microsoft authentication flow.
- Installs the Fabric profile and downloads Minecraft dependencies on first launch.
- Launches the installed Fabric profile.
- No automatic server connection yet.

## Runtime
- Windows 10/11 x64.
- Internet connection for the first installation.
- The launcher executable is published self-contained for .NET 8.

## Build
GitHub Actions builds a self-contained .NET 8 Windows x64 executable on every push to main.

## Important
Offline nickname mode does not authenticate a player's identity. A server configured with `online-mode=false` accepts the supplied nickname without verifying ownership, so use an appropriate server-side authentication or trust model if identity matters.

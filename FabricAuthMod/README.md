# Bloodrusher Auth Client

Fabric client mod for Minecraft 1.21.4. The launcher passes a short-lived ticket using the JVM property `-Dbloodrusher.ticket=...`. The mod reads and clears the property, waits until the server advertises the `bloodrusher:auth` custom payload channel, then sends `BR1:<ticket>` once.

The ticket is sent only to the configured Bloodrusher server addresses. Fabric API is required and is installed automatically by the Bloodrusher installer.

Build using Java 21 and Gradle 8.12:

```bash
gradle build
```

Output: `build/libs/BloodrusherAuthClient-0.2.0.jar`.
# PhoneBox WP

Windows Phone 8.1 WinRT companion candidate for the PhoneBox desktop agent, with a Windows 8 Metro-style status dashboard.

## Included

- Manual paste of a PhoneBox v1 pairing link, strict input checks, and a user confirmation showing the PC name and first eight certificate fingerprint characters.
- Wi-Fi claim using the upstream one-time code protocol.
- TLS 1.2 through one WinRT `StreamSocket` per host attempt. Only `Untrusted`, `InvalidName`, and `IncompleteChain` certificate errors are made ignorable; every other reported error fails closed. The app checks SHA-256 of the exact leaf certificate DER on that same socket before constructing or writing the claim code or bearer-bearing HTTP request.
- Read-only polling of `/api/state` every three seconds while the page is active. The only network operations are `POST /api/pair/claim` and `GET /api/state`; the app does not implement PhoneBox control routes, redirects, HTTP fallback, preflight connections, or retry downgrade.
- Metro tiles for CPU utilization, RAM used/total, GPU utilization/temperature, and network download/upload rates. Missing values display as dashes.
- The bearer token stays in memory and is cleared when the app loses the foreground, suspends, navigates away, or encounters a pin/response failure. The app then requires pairing again. A random 12-character device ID is generated with WinRT `CryptographicBuffer.GenerateRandom` and stored in app-local settings because the agent requires `X-PhoneBox-Device` on Wi-Fi phone requests; it is an identifier, not an authentication secret.
- Outbound HTTP headers use a bounded ASCII-only conversion (16 KiB maximum) that rejects non-ASCII before the first socket write.

## Build and device status

Open `PhoneBox.WindowsPhone81.sln` with Visual Studio 2015 Update 3 and the Windows Phone 8.1 tools. The reliability M1/S1 source at local commit `8e5710356488f0848fdc9be2310f12dd5e1adfe0` successfully built in Debug / Any CPU. The M2/S2 source changes also built successfully in Debug / Any CPU on 2026-12-13, producing `PhoneBox.WindowsPhone81/AppPackages/PhoneBox.WindowsPhone81_0.1.0.0_AnyCPU_Debug_Test/PhoneBox.WindowsPhone81_0.1.0.0_AnyCPU_Debug.appx` with no compiler warnings.

The app has **not been installed or exercised on a Lumia/emulator**. Lumia installation, emulator installation, pairing, live metrics, certificate-error behavior, lifecycle behavior, and live TLS security remain **NOT RUN**; a successful build does not establish PhoneBox interoperability or runtime behavior.

## Upstream protocol reference

The port follows PhoneBox commit `06fe2a06eee9c4d4fcc76f1378cf012e0ee8f007`:

- Pairing link producer and check display: [`Pairing.cs`](https://github.com/ersinkoc/phonebox/blob/06fe2a06eee9c4d4fcc76f1378cf012e0ee8f007/agent/PhoneBox.Agent/Pairing.cs)
- Claim and state routes: [`Program.cs`](https://github.com/ersinkoc/phonebox/blob/06fe2a06eee9c4d4fcc76f1378cf012e0ee8f007/agent/PhoneBox.Agent/Program.cs)
- Allowed LAN hosts, TLS fingerprint, and Wi-Fi token checks: [`Lan.cs`](https://github.com/ersinkoc/phonebox/blob/06fe2a06eee9c4d4fcc76f1378cf012e0ee8f007/agent/PhoneBox.Agent/Lan.cs)
- Phone request headers and Wi-Fi authorization: [`RequestGate.cs`](https://github.com/ersinkoc/phonebox/blob/06fe2a06eee9c4d4fcc76f1378cf012e0ee8f007/agent/PhoneBox.Agent/RequestGate.cs)
- State metric names and units: [`SystemMonitor.cs`](https://github.com/ersinkoc/phonebox/blob/06fe2a06eee9c4d4fcc76f1378cf012e0ee8f007/agent/PhoneBox.Agent/SystemMonitor.cs)
- Android reference behavior for claim and request headers: [`AgentLink.kt`](https://github.com/ersinkoc/phonebox/blob/06fe2a06eee9c4d4fcc76f1378cf012e0ee8f007/android/app/src/main/java/net/oxog/phonebox/deskpanel/AgentLink.kt)

# Star Citizen FleetLink plugin

The shared Windows plugin for the [MobiGlass companion](https://github.com/dembadger/star-citizen-mobiglass) and the [standalone tray forwarder](https://github.com/dembadger/star-citizen-fleetlink). Both apps supply the same read-only telemetry format. The plugin handles pairing, encrypted credential storage, filtering, buffering, forwarding and reconnects. Each host has its own pairing and starts paused. KFSC accepts one active telemetry source per member.

## Repository layout

| Project | Responsibility |
|---|---|
| `Core` | FleetLink manifest, pairing, credential store, protobuf decode, frame filtering and WebSocket forwarding |
| `Contracts` | Versioned interface through which a host gives the plugin raw frames and receives status |
| `PluginHost` | Loads the bundled or installed plugin, checks GitHub Releases and verifies and stages downloads |
| `Desktop` | Shared Windows settings, Start/Pause controls and update notifications |
| `Checks` | Loopback checks for pairing, forwarding, field filtering, contention, idle reconnect, revocation and bundled fallback |

The companion passes frames from its existing local telemetry subscriber. The standalone opens the loopback gRPC stream itself. The hosts pin this repository as a Git submodule for their bundled builds. The plugin handles the server connection in both.

## Integrate FleetLink into your app

The [host integration guide](docs/HOST-INTEGRATION.md) covers bundling, protobuf input, pairing, the sharing lifecycle and optional capabilities. It includes a C# example for apps with their own UI.

## Windows development and releases

Use .NET 10. Close the game and simulator before running `dotnet run --project Checks -c Release`. The checks bind local gRPC on port 2942 and use a separate loopback WebSocket endpoint.

The shared Windows workflow tests the code and packages `FleetLink-plugin-abi2.zip`. When releasing, keep the core version and release tag aligned, and provide release notes that describe the changes. A stable tag such as `v0.2.1` publishes the update ZIP after Windows checks pass. The apps look for a newer compatible asset on startup and every four hours. The user chooses **Install plugin update**, and a restart activates it. The loader checks the release digest before staging and falls back to the bundled plugin if an installed version cannot load.

## Forwarding privacy

The shared encoder always strips force feedback, turret data and the player’s aUEC balance. It also applies the server’s frame exclusions from the FleetLink manifest. This matches the current [KFSC Windows agent frame codec](https://github.com/ShinglyGS/kfsc/blob/main/apps/agent-windows/src/Agent.Core/FrameCodec.cs). The loopback forwarding check verifies the balance exclusion and an additional server-requested exclusion.

Fleet discovery builds can forward canonical quantum arrivals to an active fleet. The local 0.4.0 parity build adds broader live Game.log filtering and a separate, opt-in org wallet report.

## KFSC roadmap

The [KFSC handoff](docs/KFSC-HANDOFF.md) covers Steps 4–9, with ownership and a test gate for each step. Step 4 starts with a fleet list panel on KFSC’s existing Live view and an opt-in member connection. The existing telemetry feed remains available alongside it.

## Licence

The original implementation is MIT licensed. The read-only [telemetry schema](https://github.com/Sokren/sc-telemetry-deck/blob/6c368513b751c2a2a1a779c9b256dd7648db85a4/schema/sc_extrait.proto) retains its MPL 2.0 licence and notice in `Core/Telemetry`.

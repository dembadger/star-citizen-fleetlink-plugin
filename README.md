# FleetLink shared plugin

The shared FleetLink client used by the Star Citizen MobiGlass companion and the standalone FleetLink forwarder. This repository owns pairing, Windows credential storage, telemetry filtering and the FleetLink forwarding connection.

Run `dotnet run --project Checks -c Release` on Windows with the game and simulator closed. The tests use port 2942 for loopback gRPC and a separate local WebSocket endpoint.

The client implementation is MIT licensed. The included read-only [telemetry schema](https://github.com/Sokren/sc-telemetry-deck/blob/6c368513b751c2a2a1a779c9b256dd7648db85a4/schema/sc_extrait.proto) is distributed under MPL 2.0. Its source and licence notice are in `Core/Telemetry`.

The fixed host contract is in `Contracts`. `PluginHost` checks the shared repository for newer ABI-compatible release assets, verifies the published SHA-256, and stages the update for the next launch. Hosts can use its four-hour polling interval and prompt for consent before staging. A bundled version is used if the installed update fails to load.

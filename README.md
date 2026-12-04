# FleetLink shared plugin

The shared FleetLink client used by the Star Citizen MobiGlass companion and the standalone FleetLink forwarder. This repository owns pairing, Windows credential storage, telemetry filtering and the FleetLink forwarding connection.

Run `dotnet run --project Checks -c Release` on Windows with the game and simulator closed. The tests use port 2942 for loopback gRPC and a separate local WebSocket endpoint. Run `dotnet pack Core -c Release` to build the shared client package.

The client implementation is MIT licensed. The included read-only [telemetry schema](https://github.com/Sokren/sc-telemetry-deck/blob/6c368513b751c2a2a1a779c9b256dd7648db85a4/schema/sc_extrait.proto) is distributed under MPL 2.0. Its source and licence notice are in `Core/Telemetry`.

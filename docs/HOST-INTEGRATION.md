# Integrate FleetLink into a Windows app

FleetLink is a .NET 10 Windows plugin. The host owns the game telemetry subscription and provides protobuf messages. The plugin handles pairing, credential storage, filtering and forwarding. Let the user enter the address of a FleetLink-compatible service so the integration can work with other organisations.

## Pin and bundle

Pin a tested plugin commit, for example as a submodule at `dependencies/FleetLink`. In a WPF host, import the bundle relative to the host project:

```xml
<Import Project="dependencies/FleetLink/Bundle.targets" />
```

[Bundle.targets](../Bundle.targets) adds the WPF integration and places the plugin payload under `FleetLink/` beside the app. Distribute that folder intact, including dependency files and licence notices. Use the three-part version from the pinned [core project](../Core/Core.csproj) when opening the runtime.

A custom UI can reference [Contracts](../Contracts/Contracts.csproj) and [PluginHost](../PluginHost/PluginHost.csproj), then package the Core output with the same folder layout. Keep Core out of the host's assembly references. The loader shares the host's contracts assembly with the plugin.

## Pass one protobuf response per item

Provide an `IAsyncEnumerable<ReadOnlyMemory<byte>>`. Each item is one serialized `TelemetryStreamResponse` from the [telemetry schema](../Core/Telemetry/star_citizen.proto), with the gRPC envelope and compression already removed. With a generated gRPC client, use `response.ToByteArray()` from Google.Protobuf. If your app already subscribes to telemetry, give FleetLink a cancellable subscriber to that stream. Keep any pooled buffer valid until the consumer advances, and open a fresh subscription for each Start action.

## Pair, share and stop

WPF hosts can use [FleetLinkWindow](../Desktop/FleetLinkWindow.xaml.cs). Pass a per-user settings directory, device label and a cancellable frame source. Use `embedded: true` for a companion window and await `StopAsync()` during app shutdown.

With a custom UI, call `DiscoverAsync(address)`, show the returned service name, API host and pairing instructions, then call `PairAsync(code, deviceLabel)` when the user submits a code. Load the saved device pairing with `LoadPairing()`. Keep the credential file in a per-app directory under Local App Data. The plugin protects it with Windows DPAPI for the current user. Call `UnpairAsync()` when the user explicitly unpairs the device.

The example below runs one org-sharing session after the user chooses Start and a pairing is already saved. A long-lived host can keep the runtime and plugin open across sessions.

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FleetLink.Contracts;
using FleetLink.PluginHost;

static class FleetLinkExample
{
    public static async Task ShareAfterUserStartsAsync(
        Version bundledVersion,
        Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> subscribe,
        IProgress<ShareStatus> progress,
        Func<string> stopReason,
        CancellationToken stopSharing)
    {
        string settings = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExampleApp", "FleetLink");

        using var runtime = new PluginRuntime(
            Path.Combine(settings, "plugin"),
            Path.Combine(AppContext.BaseDirectory, "FleetLink"),
            bundledVersion);
        using var plugin = runtime.Open(Path.Combine(settings, "pair.dat"));
        if (plugin.LoadPairing() is null)
            throw new InvalidOperationException("Pair this device before starting sharing.");

        await plugin.ShareAsync(subscribe(stopSharing), progress, stopReason, stopSharing);
    }
}
```

Keep one forwarding task per device. On Pause or Quit, set the stop reason to `"paused"` or `"quit"` before cancelling. Await forwarding and any cancelled discovery watch before disposing the plugin and runtime. Use `IProgress<ShareStatus>` to surface waiting for telemetry, contention, retry and revocation, and marshal updates to your UI thread.

## Detect optional capabilities

Check the loaded plugin with C# interface patterns such as `plugin is IFleetDiscoveryPlugin discovery`. Also check the status returned by the service. An implementation can expose an interface while the paired service has disabled the feature or denied access.

| Interface | Host behavior |
|---|---|
| `IFleetDiscoveryPlugin` | Watch fleet availability with a separate cancellation token so discovery can continue while sharing is paused. |
| `IFleetMembershipPlugin` | Request to join or leave using the fleet ID and show the approval state. |
| `IFleetTelemetryPlugin` | Start fleet-only sharing once `CanShareFleet` is true. If the fleet advertises `ConcurrentOrgSharing`, the same paired device can run an explicit org share and a fleet share together. Keep the two tasks independently cancellable. On older servers, stop org sharing before starting fleet sharing. |
| `IFleetArrivalTelemetryPlugin` | For builds that use the host callback, supply one pending UTC arrival timestamp per call or return null. |

The local 0.4.0 parity build adds `IGameLogSettingsPlugin` for selecting a Game.log directory and `IWalletSharingPlugin` for explicit wallet opt-in. Keep wallet sharing off by default. Wallet reports are separate from normal frames and go to the org feed. Game.log forwarding uses the canonical privacy filter and follows the active sharing scope.

## ABI, updates and verification

`IFleetLinkPlugin.AbiVersion` identifies the host contract. The paired service separately advertises its telemetry protocol in the FleetLink manifest. Test the exact plugin version you bundle. Optional interfaces can be absent on older versions.

If you offer updates, `CheckAsync` looks for the ABI-compatible release asset. After the user accepts, `StageAsync` verifies and stages the asset for activation on restart. Keep the bundled payload as a fallback.

Run the [loopback checks](../Checks/Program.cs), then pair to a local service and stream simulator data. Exercise Start/Pause, reconnect, unpair and shutdown. If you expose fleets or a wallet, check the org and fleet views and verify wallet opt-out clears the report.

### Local game telemetry connection

Both Windows hosts use the FleetLink.Telemetry library for the read-only local gRPC stream. In MobiGlass, start one reader for the process and fan its raw frames out to FleetLink and recording while decoding snapshots for the MFDs. Standalone Forwarder uses its own reader while sharing.

The optional `TelemetryConnection` stream preparation callback runs before each connection attempt. It can supply protobuf request bytes and gRPC headers when the game authorization contract is known. Leave it unset for the existing empty request. Keep any future game passcode credentials separate from FleetLink pairing and out of status messages.
## Pairing website and default server

An organisation can put `fleetlink-org.json` beside the Azimuth or Blip installer and distribute both files together. FleetLink supplies the pairing instructions. Only the two URLs are configurable, and either field can be omitted.

```json
{
  "websiteUrl": "https://sc.shingly.co.uk/",
  "serverUrl": "https://sc-api.shingly.co.uk/"
}
```

Use HTTPS for hosted URLs. HTTP is supported for loopback testing. The installer copies valid defaults into the user's FleetLink settings directory without overwriting an existing profile. A saved server address or active pairing takes precedence. The **Open website** button is for unpaired setup. When both URLs are configured, it follows the configured server and hides if the user enters a different server. Pairing and sharing still require the user's action.

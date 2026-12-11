using System.Runtime.CompilerServices;
using FleetLink.Contracts;
using FleetLink.Core.Wire;

namespace FleetLink.Core;

public sealed class FleetLinkPlugin(string credentialFile) : IFleetLinkPlugin, IFleetDiscoveryPlugin, IFleetMembershipPlugin, IFleetTelemetryPlugin, IFleetArrivalTelemetryPlugin, IWalletSharingPlugin, IGameLogSettingsPlugin, ILocalPairingPlugin, IFleetOrdersPlugin
{
    private readonly PairingStore store = new(credentialFile);
    private readonly PairingClient client = new();
    private volatile bool shareWallet;
    private string? gameLogFolder;
    public void SetGameLogFolder(string? folder) => gameLogFolder = folder;
    public void SetWalletSharing(bool enabled) => shareWallet = enabled;

    private Service? service;
    private PairedMember? member;

    public PairingIdentity? LoadPairing()
    {
        member = store.Load();
        return member is null ? null : Describe(member);
    }

    public async Task<ServiceIdentity> DiscoverAsync(string address)
    {
        service = await client.DiscoverAsync(address).ConfigureAwait(false);
        return Describe(service);
    }

    public async Task<PairingIdentity> PairAsync(string code, string deviceLabel)
    {
        if (member is not null) throw new InvalidOperationException("Unpair this device before pairing again.");
        if (service is null) throw new InvalidOperationException("Find the FleetLink server first.");
        var paired = await client.PairAsync(service, code, deviceLabel).ConfigureAwait(false);
        try { store.Save(paired); }
        catch
        {
            try { await client.UnpairAsync(paired).ConfigureAwait(false); }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            throw;
        }
        member = paired;
        return Describe(paired);
    }

    public async Task UnpairAsync()
    {
        if (member is null) return;
        await client.UnpairAsync(member).ConfigureAwait(false);
        ForgetPairing();
    }

    public Task<bool> IsPairingServerReachableAsync(CancellationToken cancellationToken) =>
        member is { } paired
            ? client.IsUnpairEndpointReachableAsync(paired.Service, cancellationToken)
            : Task.FromResult(false);

    public void ForgetPairing()
    {
        store.Clear();
        member = null;
        service = null;
    }

    public Task ShareAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> frames, IProgress<ShareStatus> progress,
        Func<string> stopReason, CancellationToken cancellationToken) => ShareAsync(null, frames, progress, stopReason, cancellationToken);

    public Task ShareFleetAsync(string fleetId, IAsyncEnumerable<ReadOnlyMemory<byte>> frames,
        IProgress<ShareStatus> progress, Func<string> stopReason, CancellationToken cancellationToken) =>
        ShareAsync(fleetId, frames, progress, stopReason, cancellationToken);

    public Task ShareFleetWithArrivalsAsync(string fleetId, IAsyncEnumerable<ReadOnlyMemory<byte>> frames,
        Func<DateTimeOffset?> readArrival, IProgress<ShareStatus> progress, Func<string> stopReason,
        CancellationToken cancellationToken) =>
        ShareAsync(fleetId, frames, progress, stopReason, cancellationToken, readArrival);

    private async Task ShareAsync(string? fleetId, IAsyncEnumerable<ReadOnlyMemory<byte>> frames,
        IProgress<ShareStatus> progress, Func<string> stopReason, CancellationToken cancellationToken,
        Func<DateTimeOffset?>? readArrival = null)
    {
        if (member is not { } paired) throw new InvalidOperationException("Pair this device before sharing.");
        var forwarder = new TelemetryForwarder(client);
        var bridge = new StatusBridge(progress);
        await forwarder.RunAsync(paired, ParseFrames(frames, cancellationToken),
            bridge, stopReason, cancellationToken, fleetId, readArrival, () => shareWallet, gameLogFolder, followGameLog: true).ConfigureAwait(false);
        if (bridge.Revoked)
        {
            store.Clear();
            member = null;
            progress.Report(ShareStatus.Revoked);
        }
    }

    public IAsyncEnumerable<FleetDiscoveryUpdate> WatchFleetsAsync(CancellationToken cancellationToken) =>
        client.WatchFleetsAsync(member ?? throw new InvalidOperationException("Pair this device to discover fleets."), cancellationToken);

    public Task<string> ChangeFleetMembershipAsync(string fleetId, bool leave, CancellationToken cancellationToken) =>
        client.ChangeFleetMembershipAsync(member ?? throw new InvalidOperationException("Pair this device to join fleets."),
            fleetId, leave, cancellationToken);

    public Task AcknowledgeFleetOrderAsync(string fleetId, string orderId, CancellationToken cancellationToken) =>
        client.AcknowledgeFleetOrderAsync(member ?? throw new InvalidOperationException("Pair this device to acknowledge fleet orders."),
            fleetId, orderId, cancellationToken);

    public void Dispose() => client.Dispose();

    private static async IAsyncEnumerable<TelemetryStreamResponse> ParseFrames(IAsyncEnumerable<ReadOnlyMemory<byte>> input,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var frame in input.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return TelemetryStreamResponse.Parser.ParseFrom(frame.Span);
    }

    private static ServiceIdentity Describe(Service value) =>
        new(value.Server.AbsoluteUri, value.Name, value.Api.Authority, value.Instructions);
    private static PairingIdentity Describe(PairedMember value) => new(value.UserName, Describe(value.Service));

    private sealed class StatusBridge(IProgress<ShareStatus> progress) : IProgress<ForwardingState>
    {
        public bool Revoked { get; private set; }

        public void Report(ForwardingState value)
        {
            if (value == ForwardingState.Revoked)
            {
                Revoked = true;
                return;
            }
            progress.Report(value switch
            {
                ForwardingState.WaitingForTelemetry => ShareStatus.WaitingForTelemetry,
                ForwardingState.Connecting => ShareStatus.Connecting,
                ForwardingState.Sharing => ShareStatus.Sharing,
                ForwardingState.AnotherSource => ShareStatus.AnotherSource,
                ForwardingState.Retrying => ShareStatus.Retrying,
                ForwardingState.Disabled => ShareStatus.Disabled,
                ForwardingState.FleetEnded => ShareStatus.FleetEnded,
                _ => throw new ArgumentOutOfRangeException(nameof(value))
            });
        }
    }
}

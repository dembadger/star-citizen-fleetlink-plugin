namespace FleetLink.Contracts;

// The hosts bundle this contract. Increment AbiVersion when changing the interface or its data types.
public interface IFleetLinkPlugin : IDisposable
{
    const int AbiVersion = 1;

    PairingIdentity? LoadPairing();
    Task<ServiceIdentity> DiscoverAsync(string address);
    Task<PairingIdentity> PairAsync(string code, string deviceLabel);
    Task UnpairAsync();
    Task ShareAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> frames, IProgress<ShareStatus> progress,
        Func<string> stopReason, CancellationToken cancellationToken);
}

public sealed record ServiceIdentity(string Address, string Name, string ApiHost, string PairingInstructions);
public sealed record PairingIdentity(string UserName, ServiceIdentity Service);
public enum ShareStatus { WaitingForTelemetry, Connecting, Sharing, AnotherSource, Retrying, Disabled, Revoked }

namespace FleetLink.Contracts;

// The hosts bundle this contract. Increment AbiVersion when changing the interface or its data types.
public interface IFleetLinkPlugin : IDisposable
{
    const int AbiVersion = 3;

    PairingIdentity? LoadPairing();
    Task<ServiceIdentity> DiscoverAsync(string address);
    Task<PairingIdentity> PairAsync(string code, string deviceLabel);
    Task UnpairAsync();
    Task ShareAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> frames, IProgress<ShareStatus> progress,
        Func<string> stopReason, CancellationToken cancellationToken);
}

public sealed record ServiceIdentity(string Address, string Name, string ApiHost, string PairingInstructions);
public sealed record PairingIdentity(string UserName, ServiceIdentity Service);
public enum ShareStatus { WaitingForTelemetry, Connecting, Sharing, AnotherSource, Retrying, Disabled, Revoked, FleetEnded }

public interface ILocalPairingPlugin
{
    Task<bool> IsPairingServerReachableAsync(CancellationToken cancellationToken);
    void ForgetPairing();
}

public interface IGameLogSettingsPlugin
{
    void SetGameLogFolder(string? folder);
}

public interface IWalletSharingPlugin
{
    void SetWalletSharing(bool enabled);
}

public interface IFleetDiscoveryPlugin
{
    IAsyncEnumerable<FleetDiscoveryUpdate> WatchFleetsAsync(CancellationToken cancellationToken);
}

public sealed record FleetMemberTelemetry(string Name, string? Ship, double? Speed, double? Heading, double? Health = null);

public sealed record FleetOrder(string Id, string Text, long IssuedAt, long? AcknowledgedAt)
{
    public string Scope { get; init; } = "individual";
    public bool RequiresAcknowledgement { get; init; } = true;
    public bool CanAcknowledge => RequiresAcknowledgement && AcknowledgedAt is null;
}

public interface IFleetOrdersPlugin
{
    Task AcknowledgeFleetOrderAsync(string fleetId, string orderId, CancellationToken cancellationToken);
}

public interface IFleetMembershipPlugin
{
    Task<string> ChangeFleetMembershipAsync(string fleetId, bool leave, CancellationToken cancellationToken);
}

public interface IFleetTelemetryPlugin
{
    Task ShareFleetAsync(string fleetId, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, IProgress<ShareStatus> progress,
        Func<string> stopReason, CancellationToken cancellationToken);
}

public interface IFleetArrivalTelemetryPlugin
{
    Task ShareFleetWithArrivalsAsync(string fleetId, IAsyncEnumerable<ReadOnlyMemory<byte>> frames,
        Func<DateTimeOffset?> readArrival, IProgress<ShareStatus> progress, Func<string> stopReason,
        CancellationToken cancellationToken);
}

public sealed record DiscoverableFleet(string Id, string Name)
{
    public string? Membership { get; init; }
    public FleetOrder? Order { get; init; }
    public IReadOnlyList<FleetOrder> Orders { get; init; } = Array.Empty<FleetOrder>();
    public string? SquadName { get; init; }
    public string? SharingRequirementNotice { get; init; }
    public IReadOnlyList<FleetMemberTelemetry> Telemetry { get; init; } = Array.Empty<FleetMemberTelemetry>();
    public bool FleetTelemetryAvailable { get; init; }
    public bool ConcurrentOrgSharing { get; init; }
    public bool CanShareFleet => FleetTelemetryAvailable && Membership == "joined";

    public string? MembershipLabel => Membership switch
    {
        "pending" => "Awaiting commander approval",
        "joined" => SharingRequirementNotice ?? "Joined",
        "rejected" => "Request rejected",
        "ended" => "Fleet ended",
        _ => null,
    };

    public string? MembershipAction => Membership switch
    {
        "none" => FleetTelemetryAvailable ? "Request to join & share" : "Request to join",
        "pending" => "Cancel request",
        "joined" => "Leave fleet",
        "rejected" => "Clear rejection",
        _ => null,
    };
}
public sealed record FleetDiscoveryUpdate(FleetDiscoveryState State, IReadOnlyList<DiscoverableFleet> Fleets);
public enum FleetDiscoveryState { Available, Unsupported, Unavailable, AccessDenied, PairingRevoked }

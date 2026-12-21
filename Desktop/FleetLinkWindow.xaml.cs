using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using FleetLink.Contracts;
using FleetLink.PluginHost;

namespace FleetLink.Desktop;

/// <summary>Sharing at a glance, for host apps (a tray icon, say). The details are in <see cref="FleetLinkWindow.SharingDetails"/>.</summary>
public enum HostSharingState
{
    /// <summary>Not sharing: unpaired, disabled or paused.</summary>
    Off,
    /// <summary>Sharing is on and waiting for the game's telemetry.</summary>
    Waiting,
    Connecting,
    Sharing,
    /// <summary>Sharing is on but something needs a look: interrupted, refused, or another app is sharing.</summary>
    Attention
}

public partial class FleetLinkWindow : Window
{
    private readonly PluginRuntime runtime;
    private readonly IFleetLinkPlugin plugin;
    private readonly string disabledPath;
    private readonly string fleetAlertsPath;
    private readonly string walletPath;
    private readonly string gameLogPathSetting;
    private readonly string savedAddressPath;
    private readonly PairingProfile pairingProfile;
    private readonly string? defaultGameLogFolder;
    private CancellationTokenSource? discoveryCancellation;
    private Task? discoveryTask;
    public event Action<string>? FleetsAvailable;
    public event Action? FleetListChanged;
    public IReadOnlyList<DiscoverableFleet> AvailableFleets { get; private set; } = Array.Empty<DiscoverableFleet>();
    private readonly string label;
    private readonly Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> source;
    private readonly bool embedded;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task checks;
    private readonly Task pairingReachability;
    private bool pairingServerOffline;
    private PairingIdentity? pairing;
    private ServiceIdentity? service;
    private sealed class ShareRun
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Task Completion = Task.CompletedTask;
        public string StopReason = "paused";
        public string Status = "";
        public HostSharingState State = HostSharingState.Waiting;
    }

    private ShareRun? orgSharing;
    private ShareRun? fleetSharing;
    private ChannelWriter<DateTimeOffset>? fleetArrivals;
    private Task? operation;
    private PluginUpdate? update;
    private bool stopped;
    private bool staged;
    private string? autoShareFleetId;
    private string? activeFleetId;
    private string? preferredFleetId;
    private readonly string sharingIntentPath;
    private SharingIntent? restoreSharing;
    private bool activeFleetAllowsOrg;
    private sealed record SharingIntent(string Server, string Member, bool Org, string? Fleet);
    private bool awaitingAudience;
    private bool switchingAudience;

    public event Action? UpdateAvailable;
    public event Action? SharingStatusChanged;
    public string SharingDetails => SharingStatus.Text;
    public bool IsPaired => pairing is not null;
    public string? PairedServiceName => pairing?.Service.Name;

    public HostSharingState SharingState
    {
        get
        {
            if (stopped || pairing is null || Enabled.IsChecked != true || !IsSharingRequested) return HostSharingState.Off;
            var states = new[] { orgSharing?.State, fleetSharing?.State }.OfType<HostSharingState>().ToArray();
            foreach (var state in new[] { HostSharingState.Sharing, HostSharingState.Attention, HostSharingState.Connecting })
                if (states.Contains(state)) return state;
            return HostSharingState.Waiting;
        }
    }
    public bool IsSharingRequested => orgSharing is not null || fleetSharing is not null;
    public string FleetDiscoveryStatus => FleetStatus.Text;
    public bool CanCheckLiveFleets => CanToggleSharing && plugin is IFleetDiscoveryPlugin;

    public void EnableTelemetryPassphraseRetry(Action retry)
    {
        RetryTelemetryPassphrase.Visibility = Visibility.Visible;
        RetryTelemetryPassphrase.Click += (_, _) => retry();
    }

    private DiscoverableFleet? PreferredSharingFleet =>
        AvailableFleets.FirstOrDefault(fleet => fleet.Id == preferredFleetId && fleet.CanShareFleet)
        ?? AvailableFleets.FirstOrDefault(fleet => fleet.CanShareFleet);

    public string SharingButtonText => fleetSharing is not null ? "Stop sharing & leave fleet"
        : PreferredSharingFleet is not null ? "Resume fleet sharing"
        : orgSharing is not null ? "Pause org sharing" : "Start org sharing";

    public bool ShowOrderAcknowledgement { get; }
    public bool CanToggleSharing => !stopped && Form.IsEnabled && pairing is not null && Enabled.IsChecked == true;

    private void SetSharingStatus(string details)
    {
        SharingStatus.Text = details;
        UpdateSharingButtons();
        ShareOrg.IsChecked = orgSharing is not null;
        SharingStatusChanged?.Invoke();
    }

    private bool CanStartOrgSharing => activeFleetId is null || activeFleetAllowsOrg;

    private void UpdateSharingButtons()
    {
        Share.Content = orgSharing is null ? "Start org sharing" : "Pause org sharing";
        Share.IsEnabled = ShareOrg.IsEnabled = CanStartOrgSharing || orgSharing is not null;
        ShareFleet.Content = fleetSharing is null ? "Resume fleet sharing" : "Stop sharing & leave fleet";
        ShareFleet.Visibility = fleetSharing is not null || PreferredSharingFleet is not null
            ? Visibility.Visible : Visibility.Collapsed;
    }

    public FleetLinkWindow(string settingsDirectory, string deviceLabel,
        Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> source, bool embedded, string? gameLogFolder = null, bool showOrderAcknowledgement = true)
    {
        ShowOrderAcknowledgement = showOrderAcknowledgement;
        InitializeComponent();
        label = deviceLabel;
        this.source = source;
        this.embedded = embedded;
        disabledPath = Path.Combine(settingsDirectory, "disabled");
        fleetAlertsPath = Path.Combine(settingsDirectory, "fleet-alerts");
        sharingIntentPath = Path.Combine(settingsDirectory, "sharing-intent.json");
        savedAddressPath = Path.Combine(settingsDirectory, "server-address");
        pairingProfile = PairingProfile.Read(settingsDirectory);
        FleetAlerts.IsChecked = File.Exists(fleetAlertsPath);
        runtime = new PluginRuntime(Path.Combine(settingsDirectory, "plugin"), Path.Combine(AppContext.BaseDirectory, "FleetLink"), new Version(0, 5, 3));
        plugin = runtime.Open(Path.Combine(settingsDirectory, "pair.dat"));
        gameLogPathSetting = Path.Combine(settingsDirectory, "game-log-path");
        defaultGameLogFolder = gameLogFolder ?? Path.GetDirectoryName(Environment.GetEnvironmentVariable("SCMOBIGLAS_GAME_LOG"));
        GameLogControls.Visibility = plugin is IGameLogSettingsPlugin ? Visibility.Visible : Visibility.Collapsed;
        try { ApplyGameLog(File.Exists(gameLogPathSetting) ? File.ReadAllText(gameLogPathSetting) : null); }
        catch (IOException) { ApplyGameLog(null); }
        catch (UnauthorizedAccessException) { ApplyGameLog(null); }
        walletPath = Path.Combine(settingsDirectory, "share-wallet");
        ShareWallet.IsChecked = File.Exists(walletPath);
        ShareWallet.Visibility = plugin is IWalletSharingPlugin ? Visibility.Visible : Visibility.Collapsed;
        if (plugin is IWalletSharingPlugin wallet) wallet.SetWalletSharing(ShareWallet.IsChecked == true);
        Enabled.IsChecked = !File.Exists(disabledPath);
        try { pairing = plugin.LoadPairing(); }
        catch (Exception error) { Status.Text = error.Message; }
        Address.Text = pairing?.Service.Address ?? ReadSavedAddress() ?? pairingProfile.Server?.AbsoluteUri ?? "";
        Display();
        UpdateStatus.Text = runtime.UsingBundledFallback
            ? $"Using bundled FleetLink {runtime.ActiveVersion} after the installed update failed to load."
            : $"FleetLink {runtime.ActiveVersion}";
        checks = CheckUpdatesAsync();
        pairingReachability = WatchPairingReachabilityAsync();
        if (pairing is not null && Enabled.IsChecked == true)
        {
            try
            {
                var saved = JsonSerializer.Deserialize<SharingIntent>(File.ReadAllText(sharingIntentPath));
                if (saved is not null && saved.Server == pairing.Service.Address && saved.Member == pairing.UserName)
                {
                    if (saved.Fleet is null && saved.Org) StartSharing(null);
                    else restoreSharing = saved;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        StartFleetWatch();
    }

    private string? ReadSavedAddress()
    {
        try { return File.ReadAllText(savedAddressPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private void OpenPairingWebsite(object sender, RoutedEventArgs e)
    {
        if (pairingProfile.Website is not { } url) return;
        try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { Status.Text = "Could not open the website in your default browser."; }
    }

    private void SaveSharingIntent()
    {
        if (stopped) return;
        try
        {
            if (pairing is null || !IsSharingRequested) File.Delete(sharingIntentPath);
            else File.WriteAllText(sharingIntentPath, JsonSerializer.Serialize(new SharingIntent(
                pairing.Service.Address, pairing.UserName, orgSharing is not null, activeFleetId)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public async Task StopAsync()
    {
        if (stopped) return;
        stopped = true;
        lifetime.Cancel();
        await StopFleetWatchAsync();
        await PauseAsync("quit");
        if (operation is not null) await operation;
        await Task.WhenAll(checks, pairingReachability);
        plugin.Dispose();
        runtime.Dispose();
        lifetime.Dispose();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (stopped) return;
        e.Cancel = true;
        if (embedded) { Hide(); return; }
        await StopAsync();
        Close();
    }

    private async Task CheckUpdatesAsync()
    {
        using var timer = new PeriodicTimer(PluginRuntime.CheckInterval);
        try
        {
            do
            {
                if (staged) continue;
                try
                {
                    if (await runtime.CheckAsync(lifetime.Token) is not { } found || staged) continue;
                    update = found;
                    UpdateStatus.Text = $"FleetLink {found.Version} is available.";
                    Install.Visibility = Visibility.Visible;
                    UpdateAvailable?.Invoke();
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or
                    IOException or JsonException or KeyNotFoundException or InvalidOperationException)
                {
                    // Keep the installed plugin usable when an update check fails.
                }
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (operation is not null || stopped) return;
        Form.IsEnabled = false;
        SharingStatusChanged?.Invoke();
        operation = HandleAsync();
        await operation;
        operation = null;
        if (!stopped) Form.IsEnabled = true;
        SharingStatusChanged?.Invoke();

        async Task HandleAsync()
        {
            try { await action(); }
            catch (Exception error) { Status.Text = error.Message; }
        }
    }

    private void Display()
    {
        var current = pairing?.Service ?? service;
        UpdatePairingRemovalButton();
        Settings.IsEnabled = Enabled.IsChecked == true;
        Identity.Text = current is null ? "" : $"{current.Name} · {current.ApiHost}";
        Address.IsReadOnly = pairing is not null;
        Find.Visibility = pairing is null ? Visibility.Visible : Visibility.Collapsed;
        PairControls.Visibility = pairing is null ? Visibility.Visible : Visibility.Collapsed;
        PairingWebsite.Visibility = pairingProfile.Website is not null &&
            (pairingProfile.Server is null || (Uri.TryCreate(Address.Text, UriKind.Absolute, out var server) &&
              Uri.Compare(server, pairingProfile.Server, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped,
                  StringComparison.OrdinalIgnoreCase) == 0))
            ? Visibility.Visible : Visibility.Collapsed;
        PairedControls.Visibility = pairing is not null ? Visibility.Visible : Visibility.Collapsed;
        RefreshPairButton();
        if (Enabled.IsChecked != true) SetSharingStatus("The FleetLink plugin is disabled.");
        else if (pairing is null) SetSharingStatus("Pair this device to share telemetry.");
        else if (!IsSharingRequested) SetSharingStatus($"Paired as {pairing.UserName} · sharing paused");
    }

    private void AddressChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || pairing is not null) return;
        service = null;
        Code.Clear();
        Display();
    }

    private async void ToggleEnabled(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            if (Enabled.IsChecked == true) File.Delete(disabledPath);
            else
            {
                restoreSharing = null;
                await StopFleetWatchAsync();
                await PauseAsync("paused");
                SaveSharingIntent();
                Directory.CreateDirectory(Path.GetDirectoryName(disabledPath)!);
                File.WriteAllText(disabledPath, "");
            }
            Display();
        });
        Enabled.IsChecked = !File.Exists(disabledPath);
        Display();
        StartFleetWatch();
    }

    private async void Discover(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        Status.Text = "";
        service = null;
        Display();
        service = await plugin.DiscoverAsync(Address.Text);
        RememberServer();
        Display();
    });

    private void RememberServer()
    {
        if (service is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(savedAddressPath)!);
            File.WriteAllText(savedAddressPath, service.Address);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void PairingCodeChanged(object sender, RoutedEventArgs e) => RefreshPairButton();

    private void RefreshPairButton()
    {
        if (PairDevice is not null)
            PairDevice.IsEnabled = pairing is null && !string.IsNullOrWhiteSpace(Address.Text)
                && !string.IsNullOrWhiteSpace(Code.Password);
    }

    private async void Pair(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        Status.Text = "";
        if (service is null)
        {
            service = await plugin.DiscoverAsync(Address.Text);
            RememberServer();
            Display();
        }
        var code = Code.Password;
        Code.Clear();
        pairing = await plugin.PairAsync(code, label);
        restoreSharing = null;
        SaveSharingIntent();
        pairingServerOffline = false;
        Display();
        StartFleetWatch();
    });

    private async Task WatchPairingReachabilityAsync()
    {
        if (plugin is not ILocalPairingPlugin local) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            do
            {
                var current = pairing;
                if (current is null || operation is not null) continue;
                bool reachable = await local.IsPairingServerReachableAsync(lifetime.Token);
                if (!ReferenceEquals(current, pairing) || operation is not null) continue;
                pairingServerOffline = !reachable;
                UpdatePairingRemovalButton();
            } while (await timer.WaitForNextTickAsync(lifetime.Token));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private void UpdatePairingRemovalButton()
    {
        RemovePairing.Content = pairingServerOffline ? "Forget this device locally" : "Unpair this device";
    }

    private bool ConfirmForgetPairing() => MessageBox.Show(this,
        "Forget the pairing on this PC? The old server may still list this device. Revoke it there when the server is back online.",
        "Forget this device locally", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
        == MessageBoxResult.Yes;

    private async void Unpair(object sender, RoutedEventArgs e) => await UnpairAsync();

    /// <summary>Unpairs this device, as the Unpair button does. Check <see cref="IsPaired"/> afterwards: failures show in the window.</summary>
    public Task UnpairAsync() => RunAsync(async () =>
    {
        if (pairing is null) return;
        var local = plugin as ILocalPairingPlugin;
        bool forget = pairingServerOffline && local is not null;
        if (forget && !ConfirmForgetPairing()) return;

        await StopFleetWatchAsync();
        await PauseAsync("paused");
        try
        {
            if (!forget)
            {
                try { await plugin.UnpairAsync(); }
                catch (Exception error) when (local is not null && error is (HttpRequestException or TaskCanceledException))
                {
                    if (await local.IsPairingServerReachableAsync(lifetime.Token)) throw;
                    pairingServerOffline = true;
                    UpdatePairingRemovalButton();
                    if (!ConfirmForgetPairing()) return;
                    forget = true;
                }
            }

            if (forget) local!.ForgetPairing();
            pairing = null;
            restoreSharing = null;
            SaveSharingIntent();
            service = null;
            pairingServerOffline = false;
            preferredFleetId = null;
            autoShareFleetId = null;
            Display();
            Status.Text = forget ? "Pairing forgotten on this PC." : "Unpaired.";
        }
        finally { if (pairing is not null) StartFleetWatch(); }
    });

    private async void ToggleShare(object sender, RoutedEventArgs e) => await ToggleSharingAsync();

    private async void ToggleOrgButton(object sender, RoutedEventArgs e) => await SetOrgSharingAsync(orgSharing is null);

    public async Task ToggleSharingAsync()
    {
        if (!CanToggleSharing || awaitingAudience) return;
        var currentRun = fleetSharing;
        var currentFleet = activeFleetId;
        bool fleetRequested = PreferredSharingFleet is not null;
        awaitingAudience = true;
        try
        {
            if (currentRun is not null)
            {
                if (currentFleet is not null)
                    await UpdateFleetMembershipAsync(currentFleet, currentRun);
                return;
            }
            if (plugin is IFleetDiscoveryPlugin discovery)
            {
                await using var updates = discovery.WatchFleetsAsync(lifetime.Token).GetAsyncEnumerator();
                if (!await updates.MoveNextAsync()) return;
                var update = updates.Current;
                ShowFleets(update);
                if (update.State is not (FleetDiscoveryState.Available or FleetDiscoveryState.Unsupported or FleetDiscoveryState.AccessDenied))
                {
                    Status.Text = "Could not verify fleet availability. Try again when FleetLink is reachable.";
                    return;
                }
            }

            if (PreferredSharingFleet is { } fleet) await SwitchToFleetAsync(fleet.Id);
            else if (fleetRequested) Status.Text = "That fleet is no longer available.";
            else if (orgSharing is not null) await StopChannelAsync(orgSharing, "paused");
            else StartSharing(null);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { awaitingAudience = false; }
    }

    private async void ToggleOrgSharing(object sender, RoutedEventArgs e) => await SetOrgSharingAsync(ShareOrg.IsChecked == true);

    private Task SetOrgSharingAsync(bool enabled) => RunAsync(async () =>
    {
        if (!enabled) await StopChannelAsync(orgSharing, "paused");
        else StartSharing(null);
        RefreshSharingStatus();
    });

    public void ReportQuantumArrival(DateTimeOffset arrival)
    {
        if (fleetSharing?.Cancellation.IsCancellationRequested == false) fleetArrivals?.TryWrite(arrival);
    }

    private void RefreshSharingStatus()
    {
        var details = new[] { fleetSharing?.Status, orgSharing?.Status }.OfType<string>().Where(value => value.Length > 0);
        if (IsSharingRequested) SetSharingStatus(string.Join(" · ", details));
        else Display();
    }

    private void StartSharing(DiscoverableFleet? fleet)
    {
        if (stopped || pairing is null || Enabled.IsChecked != true) return;
        if (fleet is null)
        {
            if (orgSharing is not null || !CanStartOrgSharing) return;
        }
        else if (fleetSharing is not null || plugin is not IFleetTelemetryPlugin) return;

        var run = new ShareRun();
        if (fleet is null) orgSharing = run;
        else
        {
            fleetSharing = run;
            activeFleetId = preferredFleetId = fleet.Id;
            activeFleetAllowsOrg = fleet.ConcurrentOrgSharing;
        }
        SaveSharingIntent();
        Status.Text = "";
        run.Completion = RunSharingAsync(run, fleet);
    }

    private async Task RunSharingAsync(ShareRun run, DiscoverableFleet? fleet)
    {
        var audience = fleet?.Name ?? "the org";
        run.Status = $"Waiting for telemetry for {audience}…";
        run.State = HostSharingState.Waiting;
        RefreshSharingStatus();
        var progress = new Progress<ShareStatus>(state =>
        {
            if (run != (fleet is null ? orgSharing : fleetSharing)) return;
            if (state == ShareStatus.Revoked)
            {
                pairing = null;
                restoreSharing = null;
                SaveSharingIntent();
                service = null;
                discoveryCancellation?.Cancel();
                orgSharing?.Cancellation.Cancel();
                fleetSharing?.Cancellation.Cancel();
                ShowFleets(new FleetDiscoveryUpdate(FleetDiscoveryState.PairingRevoked, Array.Empty<DiscoverableFleet>()));
                Display();
                Status.Text = "Pairing revoked. Find the server to pair again.";
                return;
            }
            run.Status = state switch
            {
                ShareStatus.WaitingForTelemetry => $"Waiting for telemetry for {audience}…",
                ShareStatus.Connecting => $"Connecting to {audience}…",
                ShareStatus.Sharing => $"Sharing telemetry with {audience}",
                ShareStatus.FleetEnded => "Fleet sharing ended.",
                ShareStatus.AnotherSource => "Another app is sharing for this member. Waiting to retry…",
                ShareStatus.Disabled => "The server has disabled frame sharing.",
                _ => $"Connection to {audience} interrupted. Retrying…"
            };
            run.State = state switch
            {
                ShareStatus.WaitingForTelemetry or ShareStatus.FleetEnded => HostSharingState.Waiting,
                ShareStatus.Connecting => HostSharingState.Connecting,
                ShareStatus.Sharing => HostSharingState.Sharing,
                _ => HostSharingState.Attention
            };
            RefreshSharingStatus();
        });

        var arrivals = fleet is not null && plugin is IFleetArrivalTelemetryPlugin
            ? Channel.CreateBounded<DateTimeOffset>(new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest })
            : null;
        if (fleet is not null) fleetArrivals = arrivals?.Writer;
        var token = run.Cancellation.Token;
        try
        {
            await Task.Run(() => fleet is null
                ? plugin.ShareAsync(source(token), progress, () => run.StopReason, token)
                : arrivals is not null && plugin is IFleetArrivalTelemetryPlugin arrivalPlugin
                    ? arrivalPlugin.ShareFleetWithArrivalsAsync(fleet.Id, source(token),
                        () => arrivals.Reader.TryRead(out var at) ? at : null, progress, () => run.StopReason, token)
                    : ((IFleetTelemetryPlugin)plugin).ShareFleetAsync(fleet.Id, source(token), progress, () => run.StopReason, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Status.Text = $"Could not share telemetry with {audience}. {error.GetBaseException().Message}";
        }
        finally
        {
            if (fleet is null) orgSharing = null;
            else
            {
                fleetArrivals = null;
                fleetSharing = null;
                activeFleetId = null;
                activeFleetAllowsOrg = false;
            }
            SaveSharingIntent();
            run.Cancellation.Dispose();
            RefreshSharingStatus();
        }
    }

    private static async Task StopChannelAsync(ShareRun? run, string reason)
    {
        if (run is null) return;
        run.StopReason = reason;
        run.Cancellation.Cancel();
        await run.Completion;
    }

    private Task PauseAsync(string reason) =>
        Task.WhenAll(StopChannelAsync(orgSharing, reason), StopChannelAsync(fleetSharing, reason));

    private async void CheckLiveFleets(object sender, RoutedEventArgs e) => await CheckLiveFleetsAsync();

    public Task CheckLiveFleetsAsync() => RunAsync(async () =>
    {
        if (pairing is null || plugin is not IFleetDiscoveryPlugin discovery) return;
        FleetStatus.Text = "Checking for live fleets…";
        FleetListChanged?.Invoke();
        await using var updates = discovery.WatchFleetsAsync(lifetime.Token).GetAsyncEnumerator();
        if (await updates.MoveNextAsync()) ShowFleets(updates.Current);
        StartFleetWatch();
    });

    private async void AcknowledgeOrder(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiscoverableFleet { Order: { } order } fleet })
            await AcknowledgeFleetOrderAsync(fleet.Id, order.Id);
    }

    public async Task AcknowledgeFleetOrderAsync(string fleetId, string orderId)
    {
        if (plugin is not IFleetOrdersPlugin orders ||
            AvailableFleets.FirstOrDefault(entry => entry.Id == fleetId && entry.Membership == "joined") is not { } fleet)
            return;
        var order = fleet.Orders.FirstOrDefault(entry => entry.Id == orderId) ??
            (fleet.Order?.Id == orderId ? fleet.Order : null);
        if (order?.CanAcknowledge != true) return;
        await RunAsync(async () =>
        {
            await orders.AcknowledgeFleetOrderAsync(fleetId, order.Id, lifetime.Token);
            var acknowledgedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updated = AvailableFleets.Select(entry => entry.Id == fleetId
                ? entry with
                {
                    Order = entry.Order?.Id == orderId ? entry.Order with { AcknowledgedAt = acknowledgedAt } : entry.Order,
                    Orders = entry.Orders.Select(item => item.Id == orderId ? item with { AcknowledgedAt = acknowledgedAt } : item).ToArray()
                }
                : entry).ToArray();
            ShowFleets(new FleetDiscoveryUpdate(FleetDiscoveryState.Available, updated));
        });
    }

    private async void ChangeFleetMembership(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiscoverableFleet fleet })
            await ChangeFleetMembershipAsync(fleet.Id);
    }

    public Task ChangeFleetMembershipAsync(string fleetId) => UpdateFleetMembershipAsync(fleetId);

    private Task UpdateFleetMembershipAsync(string fleetId, ShareRun? stopRun = null) => RunAsync(async () =>
    {
        var fleet = AvailableFleets.FirstOrDefault(entry => entry.Id == fleetId);
        if ((stopRun is null && fleet?.MembershipAction is null) || plugin is not IFleetMembershipPlugin membership ||
            pairing is null || Enabled.IsChecked != true) return;
        try
        {
            if (stopRun is not null) await StopChannelAsync(stopRun, "paused");
            var requesting = stopRun is null && fleet?.Membership == "none";
            var state = await membership.ChangeFleetMembershipAsync(fleetId, !requesting, lifetime.Token);
            if (requesting && fleet?.FleetTelemetryAvailable == true && state is "pending" or "joined")
                autoShareFleetId = fleetId;
            else if (autoShareFleetId == fleetId)
                autoShareFleetId = null;
            var updated = AvailableFleets.Select(entry => entry.Id == fleetId ? entry with { Membership = state } : entry).ToArray();
            ShowFleets(new FleetDiscoveryUpdate(FleetDiscoveryState.Available, updated));
            StartFleetWatch();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException)
        {
            FleetStatus.Text = $"Could not update fleet membership. {error.Message}";
            FleetListChanged?.Invoke();
        }
    });

    private async Task SwitchToFleetAsync(string fleetId)
    {
        if (switchingAudience || activeFleetId == fleetId) return;
        switchingAudience = true;
        try
        {
            await StopChannelAsync(fleetSharing, "paused");
            var fleet = AvailableFleets.FirstOrDefault(entry => entry.Id == fleetId && entry.CanShareFleet);
            if (fleet is null) return;
            if (!fleet.ConcurrentOrgSharing) await StopChannelAsync(orgSharing, "paused");
            fleet = AvailableFleets.FirstOrDefault(entry => entry.Id == fleetId && entry.CanShareFleet);
            if (fleet is not null) StartSharing(fleet);
        }
        finally { switchingAudience = false; }
    }

    private void ApplyGameLog(string? file)
    {
        if (plugin is not IGameLogSettingsPlugin logs) return;
        logs.SetGameLogFolder(file is null ? defaultGameLogFolder : Path.GetDirectoryName(file));
        GameLogPath.Text = file ?? (defaultGameLogFolder is null ? "Detect Star Citizen automatically"
            : Path.Combine(defaultGameLogFolder, "Game.log"));
    }

    private async void ChooseGameLog(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select the game or simulator Game.log",
            Filter = "Game.log|Game.log",
            FileName = "Game.log",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        if (!string.Equals(Path.GetFileName(dialog.FileName), "Game.log", StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = "Select a file named Game.log.";
            return;
        }
        await RunAsync(async () =>
        {
            await PauseAsync("paused");
            Directory.CreateDirectory(Path.GetDirectoryName(gameLogPathSetting)!);
            File.WriteAllText(gameLogPathSetting, dialog.FileName);
            ApplyGameLog(dialog.FileName);
        });
    }

    private async void ResetGameLog(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await PauseAsync("paused");
        File.Delete(gameLogPathSetting);
        ApplyGameLog(null);
    });

    private void ToggleWalletSharing(object sender, RoutedEventArgs e)
    {
        if (plugin is not IWalletSharingPlugin wallet) return;
        if (ShareWallet.IsChecked != true) wallet.SetWalletSharing(false);
        try
        {
            if (ShareWallet.IsChecked == true)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(walletPath)!);
                File.WriteAllText(walletPath, "");
                wallet.SetWalletSharing(true);
            }
            else File.Delete(walletPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = error.Message;
            ShareWallet.IsChecked = false;
        }
    }

    private async void ToggleFleetAlerts(object sender, RoutedEventArgs e) => await RunAsync(() =>
    {
        if (FleetAlerts.IsChecked == true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fleetAlertsPath)!);
            File.WriteAllText(fleetAlertsPath, "");
        }
        else File.Delete(fleetAlertsPath);
        StartFleetWatch();
        return Task.CompletedTask;
    });

    private void StartFleetWatch()
    {
        if (stopped || discoveryTask is not null || pairing is null || Enabled.IsChecked != true ||
            plugin is not IFleetDiscoveryPlugin discovery) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        discoveryCancellation = cancellation;
        discoveryTask = WatchAsync(discovery, cancellation);
    }

    private async Task WatchAsync(IFleetDiscoveryPlugin discovery, CancellationTokenSource cancellation)
    {
        // Start after StartFleetWatch has installed the task and cancellation source.
        await Task.Yield();
        var seen = new HashSet<string>();
        try
        {
            await foreach (var update in discovery.WatchFleetsAsync(cancellation.Token))
            {
                ShowFleets(update);
                if (update.State != FleetDiscoveryState.Available) continue;
                var added = update.Fleets.Where(fleet => !seen.Contains(fleet.Id)).ToArray();
                if (FleetAlerts.IsChecked == true && added.Length != 0) FleetsAvailable?.Invoke(string.Join(", ", added.Select(fleet => fleet.Name)));
                seen = update.Fleets.Select(fleet => fleet.Id).ToHashSet();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            ShowFleets(new FleetDiscoveryUpdate(FleetDiscoveryState.Unavailable, Array.Empty<DiscoverableFleet>()));
        }
        finally
        {
            discoveryCancellation = null;
            discoveryTask = null;
            cancellation.Dispose();
        }
    }

    private async Task StopFleetWatchAsync()
    {
        discoveryCancellation?.Cancel();
        if (discoveryTask is not null) await discoveryTask;
        AvailableFleets = Array.Empty<DiscoverableFleet>();
        UpdateSharingButtons();
        Fleets.ItemsSource = AvailableFleets;
        FleetStatus.Text = "";
        FleetListChanged?.Invoke();
    }

    private void ShowFleets(FleetDiscoveryUpdate update)
    {
        AvailableFleets = update.Fleets;
        if (AvailableFleets.FirstOrDefault(fleet => fleet.Id == activeFleetId) is { } activeFleet)
            activeFleetAllowsOrg = activeFleet.ConcurrentOrgSharing;
        RefreshSharingStatus();
        Fleets.ItemsSource = AvailableFleets;
        FleetStatus.Text = update.State switch
        {
            FleetDiscoveryState.Available => AvailableFleets.Count == 0 ? "No fleets are live." : "",
            FleetDiscoveryState.Unsupported => "Fleet discovery is unavailable on this server.",
            FleetDiscoveryState.AccessDenied => "This member cannot access fleet discovery.",
            FleetDiscoveryState.PairingRevoked => "Pair this device again to discover fleets.",
            _ => "Could not reach fleet discovery."
        };
        FleetListChanged?.Invoke();

        if (update.State != FleetDiscoveryState.Available) return;
        if (restoreSharing is { } saved)
        {
            restoreSharing = null;
            if (AvailableFleets.FirstOrDefault(fleet => fleet.Id == saved.Fleet && fleet.CanShareFleet) is { } previous)
                StartSharing(previous);
            if (saved.Org) StartSharing(null);
            SaveSharingIntent();
        }
        if (activeFleetId is { } active && !AvailableFleets.Any(fleet => fleet.Id == active && fleet.CanShareFleet))
            _ = StopChannelAsync(fleetSharing, "paused");
        if (autoShareFleetId is not { } pending)
        {
            return;
        }
        var target = AvailableFleets.FirstOrDefault(fleet => fleet.Id == pending);
        if (target?.CanShareFleet == true)
        {
            autoShareFleetId = null;
            _ = SwitchToFleetAsync(pending);
        }
        else if (update.State == FleetDiscoveryState.Available && target?.Membership != "pending")
        {
            autoShareFleetId = null;
        }
    }

    private async void InstallUpdate(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (update is not { } pending) return;
        await runtime.StageAsync(pending, lifetime.Token);
        staged = true;
        Install.Visibility = Visibility.Collapsed;
        UpdateStatus.Text = $"FleetLink {pending.Version} is ready. Restart the app to apply it.";
    });
}

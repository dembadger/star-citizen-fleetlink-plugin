using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using FleetLink.Contracts;
using FleetLink.PluginHost;

namespace FleetLink.Desktop;

public partial class FleetLinkWindow : Window
{
    private readonly PluginRuntime runtime;
    private readonly IFleetLinkPlugin plugin;
    private readonly string disabledPath;
    private readonly string fleetAlertsPath;
    private readonly string walletPath;
    private readonly string gameLogPathSetting;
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
    private PairingIdentity? pairing;
    private ServiceIdentity? service;
    private CancellationTokenSource? sharing;
    private Task? shareTask;
    private ChannelWriter<DateTimeOffset>? fleetArrivals;
    private Task? operation;
    private PluginUpdate? update;
    private bool stopped;
    private bool staged;
    private string stopReason = "paused";
    private string? autoShareFleetId;
    private string? activeFleetId;
    private string? preferredFleetId;
    private bool awaitingAudience;
    private bool switchingAudience;

    public event Action? UpdateAvailable;
    public event Action? SharingStatusChanged;
    public string SharingDetails => SharingStatus.Text;
    public bool IsSharingRequested => sharing is not null;
    public string FleetDiscoveryStatus => FleetStatus.Text;
    public bool CanCheckLiveFleets => CanToggleSharing && plugin is IFleetDiscoveryPlugin;

    private DiscoverableFleet? PreferredSharingFleet =>
        AvailableFleets.FirstOrDefault(fleet => fleet.Id == preferredFleetId && fleet.CanShareFleet)
        ?? AvailableFleets.FirstOrDefault(fleet => fleet.CanShareFleet);

    public string SharingButtonText => IsSharingRequested ? "Pause sharing"
        : PreferredSharingFleet is null ? "Start org sharing" : "Resume fleet sharing";

    public bool CanToggleSharing => !stopped && Form.IsEnabled && pairing is not null && Enabled.IsChecked == true;

    private void SetSharingStatus(string details)
    {
        SharingStatus.Text = details;
        Share.Content = SharingButtonText;
        SharingStatusChanged?.Invoke();
    }

    public FleetLinkWindow(string settingsDirectory, string deviceLabel,
        Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> source, bool embedded, string? gameLogFolder = null)
    {
        InitializeComponent();
        label = deviceLabel;
        this.source = source;
        this.embedded = embedded;
        disabledPath = Path.Combine(settingsDirectory, "disabled");
        fleetAlertsPath = Path.Combine(settingsDirectory, "fleet-alerts");
        FleetAlerts.IsChecked = File.Exists(fleetAlertsPath);
        runtime = new PluginRuntime(Path.Combine(settingsDirectory, "plugin"), Path.Combine(AppContext.BaseDirectory, "FleetLink"), new Version(0, 4, 1));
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
        if (pairing is not null) Address.Text = pairing.Service.Address;
        Display();
        UpdateStatus.Text = runtime.UsingBundledFallback
            ? $"Using bundled FleetLink {runtime.ActiveVersion} after the installed update failed to load."
            : $"FleetLink {runtime.ActiveVersion}";
        checks = CheckUpdatesAsync();
        StartFleetWatch();
    }

    public async Task StopAsync()
    {
        if (stopped) return;
        stopped = true;
        lifetime.Cancel();
        await StopFleetWatchAsync();
        await PauseAsync("quit");
        if (operation is not null) await operation;
        await checks;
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
        Settings.IsEnabled = Enabled.IsChecked == true;
        Identity.Text = current is null ? "" : $"{current.Name} · {current.ApiHost}";
        Address.IsReadOnly = pairing is not null;
        Find.Visibility = pairing is null ? Visibility.Visible : Visibility.Collapsed;
        PairControls.Visibility = pairing is null && service is not null ? Visibility.Visible : Visibility.Collapsed;
        PairedControls.Visibility = pairing is not null ? Visibility.Visible : Visibility.Collapsed;
        Instructions.Text = current?.PairingInstructions ?? "";
        if (Enabled.IsChecked != true) SetSharingStatus("The FleetLink plugin is disabled.");
        else if (pairing is null) SetSharingStatus("Pair this device to share telemetry.");
        else if (sharing is null) SetSharingStatus($"Paired as {pairing.UserName} · sharing paused");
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
                await StopFleetWatchAsync();
                await PauseAsync("paused");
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
        Display();
    });

    private async void Pair(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        Status.Text = "";
        var code = Code.Password;
        Code.Clear();
        pairing = await plugin.PairAsync(code, label);
        Display();
        StartFleetWatch();
    });

    private async void Unpair(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await StopFleetWatchAsync();
        await PauseAsync("paused");
        await plugin.UnpairAsync();
        pairing = null;
        service = null;
        Display();
        Status.Text = "Unpaired.";
    });

    private async void ToggleShare(object sender, RoutedEventArgs e) => await ToggleSharingAsync();

    public async Task ToggleSharingAsync()
    {
        if (!CanToggleSharing) return;
        if (sharing is not null)
        {
            await RunAsync(() => PauseAsync("paused"));
            return;
        }

        if (awaitingAudience) return;
        awaitingAudience = true;
        DiscoverableFleet? fleet;
        try
        {
            if (plugin is IFleetDiscoveryPlugin discovery)
            {
                await using var updates = discovery.WatchFleetsAsync(lifetime.Token).GetAsyncEnumerator();
                if (!await updates.MoveNextAsync()) return;
                var update = updates.Current;
                ShowFleets(update);
                if (update.State is not (FleetDiscoveryState.Available or FleetDiscoveryState.Unsupported))
                {
                    SetSharingStatus("Could not verify the sharing audience. Try again when FleetLink is reachable.");
                    return;
                }
                if (PreferredSharingFleet is null && update.Fleets.Any(entry => entry.Membership is "pending"))
                {
                    SetSharingStatus("Sharing paused while awaiting fleet approval.");
                    return;
                }
            }
            fleet = PreferredSharingFleet;
            autoShareFleetId = null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        finally { awaitingAudience = false; }
        await StartSharingAsync(fleet);
    }

    public void ReportQuantumArrival(DateTimeOffset arrival)
    {
        if (sharing?.IsCancellationRequested == false) fleetArrivals?.TryWrite(arrival);
    }

    private async Task StartSharingAsync(DiscoverableFleet? fleet)
    {
        if (sharing is not null || stopped || pairing is null || Enabled.IsChecked != true) return;
        if (fleet is not null && plugin is not IFleetTelemetryPlugin) return;
        activeFleetId = fleet?.Id;
        if (fleet is not null) preferredFleetId = fleet.Id;
        var audience = fleet is null ? "the org" : fleet.Name;
        var cancellation = new CancellationTokenSource();
        sharing = cancellation;
        Status.Text = "";
        stopReason = "paused";
        Share.Content = "Pause sharing";
        SetSharingStatus($"Share with {audience}: waiting for local telemetry…");
        ShareStatus? lastState = null;
        var progress = new Progress<ShareStatus>(state =>
        {
            lastState = state;
            if (sharing != cancellation && state != ShareStatus.Revoked) return;
            if (state == ShareStatus.Revoked)
            {
                pairing = null;
                service = null;
                discoveryCancellation?.Cancel();
                ShowFleets(new FleetDiscoveryUpdate(FleetDiscoveryState.PairingRevoked, Array.Empty<DiscoverableFleet>()));
                Display();
                Status.Text = "Pairing revoked. Find the server to pair again.";
                return;
            }
            var details = state switch
            {
                ShareStatus.WaitingForTelemetry => "Waiting for local telemetry…",
                ShareStatus.Connecting => "Connecting to FleetLink…",
                ShareStatus.Sharing => $"Sharing telemetry with {audience}",
                ShareStatus.FleetEnded => "Fleet sharing ended.",
                ShareStatus.AnotherSource => "Another app is sharing for this member. Waiting to retry…",
                ShareStatus.Disabled => "The server has disabled frame sharing.",
                _ => "FleetLink connection interrupted. Retrying…"
            };
            SetSharingStatus(details);
        });

        var arrivals = fleet is not null && plugin is IFleetArrivalTelemetryPlugin
            ? Channel.CreateBounded<DateTimeOffset>(new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest })
            : null;
        fleetArrivals = arrivals?.Writer;
        shareTask = Task.Run(() => fleet is null
            ? plugin.ShareAsync(source(cancellation.Token), progress, () => stopReason, cancellation.Token)
            : arrivals is not null && plugin is IFleetArrivalTelemetryPlugin arrivalPlugin
                ? arrivalPlugin.ShareFleetWithArrivalsAsync(fleet.Id, source(cancellation.Token),
                    () => arrivals.Reader.TryRead(out var at) ? at : null, progress, () => stopReason, cancellation.Token)
                : ((IFleetTelemetryPlugin)plugin).ShareFleetAsync(fleet.Id, source(cancellation.Token), progress, () => stopReason, cancellation.Token));
        Exception? failure = null;
        try { await shareTask; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            failure = error.GetBaseException();
            Status.Text = $"Could not share telemetry. {failure.Message}";
        }
        finally
        {
            fleetArrivals = null;
            shareTask = null;
            sharing = null;
            activeFleetId = null;
            cancellation.Dispose();
            Share.Content = SharingButtonText;
            if (failure is not null) SetSharingStatus(Status.Text);
            else if (lastState == ShareStatus.Disabled) SetSharingStatus("The server has disabled frame sharing.");
            else if (lastState == ShareStatus.FleetEnded) SetSharingStatus("Fleet sharing ended.");
            else Display();
        }
    }

    private async Task PauseAsync(string reason)
    {
        if (sharing is null || shareTask is null) return;
        stopReason = reason;
        sharing.Cancel();
        try { await shareTask; }
        catch (Exception) { /* The sharing handler reports failures. */ }
        Display();
        if (pairing is not null) SetSharingStatus($"Paired as {pairing.UserName} · sharing paused");
    }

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

    private async void ChangeFleetMembership(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DiscoverableFleet fleet })
            await ChangeFleetMembershipAsync(fleet.Id);
    }

    public Task ChangeFleetMembershipAsync(string fleetId) => RunAsync(async () =>
    {
        var fleet = AvailableFleets.FirstOrDefault(entry => entry.Id == fleetId);
        if (fleet?.MembershipAction is null || plugin is not IFleetMembershipPlugin membership ||
            pairing is null || Enabled.IsChecked != true) return;
        try
        {
            var requesting = fleet.Membership == "none";
            if (requesting && fleet.FleetTelemetryAvailable && activeFleetId is null)
                await PauseAsync("paused");
            var state = await membership.ChangeFleetMembershipAsync(fleet.Id, !requesting, lifetime.Token);
            if (requesting && fleet.FleetTelemetryAvailable && state is "pending" or "joined")
                autoShareFleetId = fleet.Id;
            else if (autoShareFleetId == fleet.Id)
                autoShareFleetId = null;
            var updated = AvailableFleets.Select(entry => entry.Id == fleet.Id ? entry with { Membership = state } : entry).ToArray();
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
        try { await PauseAsync("paused"); }
        finally { switchingAudience = false; }
        var fleet = AvailableFleets.FirstOrDefault(entry => entry.Id == fleetId && entry.CanShareFleet);
        if (fleet is not null) await StartSharingAsync(fleet);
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

    private async void ToggleFleetAlerts(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (FleetAlerts.IsChecked == true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fleetAlertsPath)!);
            File.WriteAllText(fleetAlertsPath, "");
            StartFleetWatch();
        }
        else
        {
            File.Delete(fleetAlertsPath);
            if (!HasActiveMembership()) await StopFleetWatchAsync();
        }
    });

    private bool HasActiveMembership() =>
        AvailableFleets.Any(fleet => fleet.Membership is "pending" or "joined");

    private void StartFleetWatch()
    {
        if (stopped || discoveryTask is not null || pairing is null || Enabled.IsChecked != true ||
            plugin is not IFleetDiscoveryPlugin discovery) return;
        if (FleetAlerts.IsChecked != true && !HasActiveMembership()) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        discoveryCancellation = cancellation;
        discoveryTask = WatchAsync(discovery, cancellation);
    }

    private async Task WatchAsync(IFleetDiscoveryPlugin discovery, CancellationTokenSource cancellation)
    {
        // Start after StartFleetWatch has installed the task and cancellation source.
        await Task.Yield();
        var seen = new HashSet<string>();
        CheckFleets.IsEnabled = false;
        try
        {
            await foreach (var update in discovery.WatchFleetsAsync(cancellation.Token))
            {
                ShowFleets(update);
                if (update.State != FleetDiscoveryState.Available) continue;
                var added = update.Fleets.Where(fleet => !seen.Contains(fleet.Id)).ToArray();
                if (FleetAlerts.IsChecked == true && added.Length != 0) FleetsAvailable?.Invoke(string.Join(", ", added.Select(fleet => fleet.Name)));
                seen = update.Fleets.Select(fleet => fleet.Id).ToHashSet();
                if (FleetAlerts.IsChecked != true && !HasActiveMembership()) break;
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
            CheckFleets.IsEnabled = true;
        }
    }

    private async Task StopFleetWatchAsync()
    {
        discoveryCancellation?.Cancel();
        if (discoveryTask is not null) await discoveryTask;
        AvailableFleets = Array.Empty<DiscoverableFleet>();
        Share.Content = SharingButtonText;
        Fleets.ItemsSource = AvailableFleets;
        FleetStatus.Text = "";
        FleetListChanged?.Invoke();
    }

    private void ShowFleets(FleetDiscoveryUpdate update)
    {
        AvailableFleets = update.Fleets;
        Share.Content = SharingButtonText;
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
        if (activeFleetId is { } active && !AvailableFleets.Any(fleet => fleet.Id == active && fleet.CanShareFleet))
            _ = PauseAsync("paused");
        if (autoShareFleetId is not { } pending)
        {
            if (activeFleetId is null && sharing is not null && PreferredSharingFleet is { } approved)
                _ = SwitchToFleetAsync(approved.Id);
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

using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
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
    private readonly string label;
    private readonly Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> source;
    private readonly bool embedded;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task checks;
    private PairingIdentity? pairing;
    private ServiceIdentity? service;
    private CancellationTokenSource? sharing;
    private Task? shareTask;
    private Task? operation;
    private PluginUpdate? update;
    private bool stopped;
    private bool staged;
    private string stopReason = "paused";

    public event Action? UpdateAvailable;
    public event Action? SharingStatusChanged;
    public string SharingDetails => SharingStatus.Text;
    public bool IsSharingRequested => sharing is not null;
    public bool CanToggleSharing => !stopped && Form.IsEnabled && pairing is not null && Enabled.IsChecked == true;

    private void SetSharingStatus(string details)
    {
        SharingStatus.Text = details;
        SharingStatusChanged?.Invoke();
    }

    public FleetLinkWindow(string settingsDirectory, string deviceLabel,
        Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> source, bool embedded)
    {
        InitializeComponent();
        label = deviceLabel;
        this.source = source;
        this.embedded = embedded;
        disabledPath = Path.Combine(settingsDirectory, "disabled");
        runtime = new PluginRuntime(Path.Combine(settingsDirectory, "plugin"), Path.Combine(AppContext.BaseDirectory, "FleetLink"), new Version(0, 2, 0));
        plugin = runtime.Open(Path.Combine(settingsDirectory, "pair.dat"));
        Enabled.IsChecked = !File.Exists(disabledPath);
        try { pairing = plugin.LoadPairing(); }
        catch (Exception error) { Status.Text = error.Message; }
        if (pairing is not null) Address.Text = pairing.Service.Address;
        Display();
        UpdateStatus.Text = runtime.UsingBundledFallback
            ? $"Using bundled FleetLink {runtime.ActiveVersion} after the installed update failed to load."
            : $"FleetLink {runtime.ActiveVersion}";
        checks = CheckUpdatesAsync();
    }

    public async Task StopAsync()
    {
        if (stopped) return;
        stopped = true;
        lifetime.Cancel();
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
                await PauseAsync("paused");
                Directory.CreateDirectory(Path.GetDirectoryName(disabledPath)!);
                File.WriteAllText(disabledPath, "");
            }
            Display();
        });
        Enabled.IsChecked = !File.Exists(disabledPath);
        Display();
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
    });

    private async void Unpair(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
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

        var cancellation = new CancellationTokenSource();
        sharing = cancellation;
        Status.Text = "";
        stopReason = "paused";
        Share.Content = "Pause sharing";
        SetSharingStatus("Waiting for local telemetry…");
        ShareStatus? lastState = null;
        var progress = new Progress<ShareStatus>(state =>
        {
            lastState = state;
            if (sharing != cancellation && state != ShareStatus.Revoked) return;
            if (state == ShareStatus.Revoked)
            {
                pairing = null;
                service = null;
                Display();
                Status.Text = "Pairing revoked. Find the server to pair again.";
                return;
            }
            var details = state switch
            {
                ShareStatus.WaitingForTelemetry => "Waiting for local telemetry…",
                ShareStatus.Connecting => "Connecting to FleetLink…",
                ShareStatus.Sharing => "Sending telemetry to FleetLink",
                ShareStatus.AnotherSource => "Another app is sharing for this member. Waiting to retry…",
                ShareStatus.Disabled => "The server has disabled frame sharing.",
                _ => "FleetLink connection interrupted. Retrying…"
            };
            SetSharingStatus(details);
        });

        shareTask = Task.Run(() => plugin.ShareAsync(source(cancellation.Token), progress, () => stopReason, cancellation.Token));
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
            shareTask = null;
            sharing = null;
            cancellation.Dispose();
            Share.Content = "Start sharing";
            if (failure is not null) SetSharingStatus(Status.Text);
            else if (lastState == ShareStatus.Disabled) SetSharingStatus("The server has disabled frame sharing.");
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

    private async void InstallUpdate(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (update is not { } pending) return;
        await runtime.StageAsync(pending, lifetime.Token);
        staged = true;
        Install.Visibility = Visibility.Collapsed;
        UpdateStatus.Text = $"FleetLink {pending.Version} is ready. Restart the app to apply it.";
    });
}

using System.Windows;
using System.Windows.Controls;
using FleetLink.Telemetry;

namespace FleetLink.Desktop;

/// <summary>Prompts on the desktop only, after the local game requests authentication.</summary>
public static class GameTelemetryPassphrase
{
    public static TelemetryPassphraseSession Create(Func<Window?> owner)
    {
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        return new TelemetryPassphraseSession((rejected, token) =>
            dispatcher.InvokeAsync(() => Show(owner(), rejected, token), System.Windows.Threading.DispatcherPriority.Normal, token).Task);
    }

    private static string? Show(Window? owner, bool rejected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var body = new StackPanel { Margin = new Thickness(18) };
        body.Children.Add(new TextBlock
        {
            Text = rejected
                ? "The game rejected the previous passphrase. Copy the current Game Telemetry Passphrase from Options → FIOP."
                : "Copy the Game Telemetry Passphrase from Star Citizen’s Options → FIOP.",
            TextWrapping = TextWrapping.Wrap,
        });
        var password = new PasswordBox { MaxLength = 128, Margin = new Thickness(0, 12, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(password, "Game Telemetry Passphrase");
        body.Children.Add(password);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 82, Padding = new Thickness(8, 4, 8, 4) };
        var connect = new Button { Content = "Connect", IsDefault = true, IsEnabled = false, MinWidth = 82,
            Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(cancel);
        actions.Children.Add(connect);
        body.Children.Add(actions);
        var window = new Window
        {
            Title = "Star Citizen telemetry passphrase",
            Width = 430,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner?.IsVisible == true ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = owner?.IsVisible != true,
            Content = body,
        };
        if (owner?.IsVisible == true) window.Owner = owner;
        password.PasswordChanged += (_, _) => connect.IsEnabled = !string.IsNullOrWhiteSpace(password.Password)
            && password.Password.All(c => c is >= ' ' and <= '~');
        connect.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => password.Focus();
        using var cancellation = token.Register(() => window.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (window.IsVisible) window.Close();
        })));
        var value = window.ShowDialog() == true && !token.IsCancellationRequested ? password.Password : null;
        password.Clear();
        return value;
    }
}

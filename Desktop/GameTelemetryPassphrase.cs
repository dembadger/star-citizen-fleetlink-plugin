using System.Windows;
using System.Windows.Controls;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FleetLink.Telemetry;

namespace FleetLink.Desktop;

/// <summary>Prompts on the desktop only, after the local game requests authentication.</summary>
public static class GameTelemetryPassphrase
{
    public static TelemetryPassphraseSession Create(Func<Window?> owner, bool modeless = false)
    {
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FleetLink", "game-telemetry-passphrase.dat");
        return new TelemetryPassphraseSession((rejected, token) =>
            dispatcher.InvokeAsync(() => ShowAsync(owner(), rejected, token, modeless),
                System.Windows.Threading.DispatcherPriority.Normal, token).Task.Unwrap(),
            () => Load(path), value => Save(path, value));
    }

    private static string? Load(string path)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    private static void Save(string path, string? value)
    {
        try
        {
            if (value is null)
            {
                File.Delete(path);
                return;
            }
            if (Load(path) == value) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temporary, ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // The current app session can still reconnect with its in-memory credential.
        }
    }

    private static async Task<string?> ShowAsync(Window? owner, bool rejected, CancellationToken token, bool modeless)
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
        var visiblePassword = new TextBox { MaxLength = 128, Margin = password.Margin, Visibility = Visibility.Collapsed };
        var reveal = new CheckBox { Content = "Show passphrase", Margin = new Thickness(0, 0, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(password, "Game Telemetry Passphrase");
        System.Windows.Automation.AutomationProperties.SetName(visiblePassword, "Game Telemetry Passphrase");
        body.Children.Add(password);
        body.Children.Add(visiblePassword);
        body.Children.Add(reveal);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 82, Padding = new Thickness(8, 4, 8, 4) };
        var connect = new Button { Content = "Connect", IsDefault = true, IsEnabled = false, MinWidth = 82,
            Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(cancel);
        actions.Children.Add(connect);
        body.Children.Add(actions);
        string ReadPassword() => reveal.IsChecked == true ? visiblePassword.Text : password.Password;
        void RefreshConnect()
        {
            var value = ReadPassword();
            connect.IsEnabled = !string.IsNullOrWhiteSpace(value) && value.All(c => c is >= ' ' and <= '~');
        }
        password.PasswordChanged += (_, _) => RefreshConnect();
        visiblePassword.TextChanged += (_, _) => RefreshConnect();
        reveal.Checked += (_, _) =>
        {
            visiblePassword.Text = password.Password;
            password.Clear();
            password.Visibility = Visibility.Collapsed;
            visiblePassword.Visibility = Visibility.Visible;
            RefreshConnect();
        };
        reveal.Unchecked += (_, _) =>
        {
            password.Password = visiblePassword.Text;
            visiblePassword.Clear();
            visiblePassword.Visibility = Visibility.Collapsed;
            password.Visibility = Visibility.Visible;
            RefreshConnect();
        };
        void ClearPassword()
        {
            password.Clear();
            visiblePassword.Clear();
        }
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
        if (modeless)
        {
            // Leave the host dispatcher and game window interactive while waiting for credentials.
            window.ShowActivated = false;
            window.ShowInTaskbar = true;
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancel.IsCancel = false;
            cancel.Click += (_, _) => window.Close();
            connect.Click += (_, _) => { response.TrySetResult(ReadPassword()); window.Close(); };
            window.Closed += (_, _) => { ClearPassword(); response.TrySetResult(null); };
            using var registration = token.Register(() => window.Dispatcher.BeginInvoke(new Action(() => window.Close())));
            window.Show();
            var result = await response.Task;
            return token.IsCancellationRequested ? null : result;
        }
        if (owner?.IsVisible == true) window.Owner = owner;
        connect.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => password.Focus();
        using var cancellation = token.Register(() => window.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (window.IsVisible) window.Close();
        })));
        var value = window.ShowDialog() == true && !token.IsCancellationRequested ? ReadPassword() : null;
        ClearPassword();
        return value;
    }
}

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
    public static TelemetryPassphraseSession Create(Func<Window?> owner)
    {
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FleetLink", "game-telemetry-passphrase.dat");
        return new TelemetryPassphraseSession((rejected, token) =>
            dispatcher.InvokeAsync(() => Show(owner(), rejected, token), System.Windows.Threading.DispatcherPriority.Normal, token).Task,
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
        var visiblePassword = new TextBox { MaxLength = 128, Margin = password.Margin, Visibility = Visibility.Collapsed };
        System.Windows.Automation.AutomationProperties.SetName(visiblePassword, "Game Telemetry Passphrase");
        body.Children.Add(visiblePassword);
        var showPassword = new CheckBox { Content = "Show passphrase", Margin = new Thickness(0, 0, 0, 12) };
        body.Children.Add(showPassword);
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
        string CurrentPassword() => showPassword.IsChecked == true ? visiblePassword.Text : password.Password;
        void UpdateConnect()
        {
            var value = CurrentPassword();
            connect.IsEnabled = !string.IsNullOrWhiteSpace(value) && value.All(c => c is >= ' ' and <= '~');
        }
        password.PasswordChanged += (_, _) => UpdateConnect();
        visiblePassword.TextChanged += (_, _) => UpdateConnect();
        showPassword.Click += (_, _) =>
        {
            if (showPassword.IsChecked == true)
            {
                visiblePassword.Text = password.Password;
                password.Clear();
                password.Visibility = Visibility.Collapsed;
                visiblePassword.Visibility = Visibility.Visible;
                visiblePassword.Focus();
                visiblePassword.CaretIndex = visiblePassword.Text.Length;
            }
            else
            {
                password.Password = visiblePassword.Text;
                visiblePassword.Clear();
                visiblePassword.Visibility = Visibility.Collapsed;
                password.Visibility = Visibility.Visible;
                password.Focus();
            }
            UpdateConnect();
        };
        connect.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => password.Focus();
        using var cancellation = token.Register(() => window.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (window.IsVisible) window.Close();
        })));
        var value = window.ShowDialog() == true && !token.IsCancellationRequested ? CurrentPassword() : null;
        password.Clear();
        visiblePassword.Clear();
        return value;
    }
}

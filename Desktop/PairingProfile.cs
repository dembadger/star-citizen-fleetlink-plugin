using System.IO;
using System.Text.Json;

namespace FleetLink.Desktop;

internal sealed record PairingProfile(Uri? Website, Uri? Server)
{
    private const string FileName = "fleetlink-org.json";

    internal static PairingProfile Read(string settingsDirectory) =>
        ReadFile(Path.Combine(settingsDirectory, FileName))
        ?? ReadFile(Path.Combine(AppContext.BaseDirectory, FileName))
        ?? new(null, null);

    internal static void ImportFromInstaller(string settingsDirectory)
    {
        var source = Path.Combine(AppContext.BaseDirectory, FileName);
        var target = Path.Combine(settingsDirectory, FileName);
        if (File.Exists(target) || ReadFile(source) is not { } profile) return;
        Directory.CreateDirectory(settingsDirectory);
        var temporary = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                websiteUrl = profile.Website?.AbsoluteUri,
                serverUrl = profile.Server?.AbsoluteUri
            }));
            try { File.Move(temporary, target); }
            catch (IOException) when (File.Exists(target)) { }
        }
        finally { File.Delete(temporary); }
    }

    private static PairingProfile? ReadFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 4096) return null;
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            var website = ReadUrl(json.RootElement, "websiteUrl");
            var server = ReadUrl(json.RootElement, "serverUrl");
            return website is null && server is null ? null : new(website, server);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static Uri? ReadUrl(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        Uri.TryCreate(value.GetString(), UriKind.Absolute, out var url) &&
        (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)) &&
        string.IsNullOrEmpty(url.UserInfo)
            ? url : null;
}

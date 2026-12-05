using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using FleetLink.Contracts;

namespace FleetLink.PluginHost;

public sealed record PluginUpdate(Version Version, string Tag, string Sha256, long Size);

public sealed class PluginRuntime : IDisposable
{
    private const string Repository = "dembadger/star-citizen-fleetlink-plugin";
    private const string EntryAssembly = "FleetLink.Core.dll";
    private const string EntryType = "FleetLink.Core.FleetLinkPlugin";
    private static readonly string Asset = $"FleetLink-plugin-abi{IFleetLinkPlugin.AbiVersion}.zip";
    private const long MaxPackageBytes = 16 * 1024 * 1024;
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string root;
    private readonly string bundled;
    private readonly Version bundledVersion;
    private bool opened;
    private PluginLoadContext? activeContext;

    public Version ActiveVersion { get; private set; }
    public bool UsingBundledFallback { get; private set; }

    public PluginRuntime(string updateDirectory, string bundledDirectory, Version bundledVersion)
    {
        root = Path.GetFullPath(updateDirectory);
        bundled = Path.GetFullPath(bundledDirectory);
        this.bundledVersion = bundledVersion;
        ActiveVersion = bundledVersion;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("StarCitizen-FleetLink/1");
    }

    public IFleetLinkPlugin Open(string credentialFile)
    {
        if (opened) throw new InvalidOperationException("This plugin runtime is already in use.");
        opened = true;
        var selection = Path.Combine(root, "selected-version");
        if (File.Exists(selection))
        {
            try
            {
                if (TryVersion(File.ReadAllText(selection).Trim(), out var selected) && selected > bundledVersion)
                {
                    var plugin = Load(Path.Combine(root, selected.ToString()), credentialFile);
                    ActiveVersion = selected;
                    return plugin;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                BadImageFormatException or TypeLoadException or MissingMethodException or TargetInvocationException or InvalidCastException or InvalidOperationException)
            {
                UsingBundledFallback = true;
            }
        }
        return Load(bundled, credentialFile);
    }

    public async Task<PluginUpdate?> CheckAsync(CancellationToken token)
    {
        using var response = await http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        string? tag = release.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !TryVersion(tag[1..], out var version) || version <= ActiveVersion)
            return null;
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != Asset) continue;
            var size = asset.GetProperty("size").GetInt64();
            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            if (size is <= 0 or > MaxPackageBytes || digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                digest.Length != 71 || !digest.AsSpan(7).ToString().All(Uri.IsHexDigit))
                throw new InvalidDataException("FleetLink release asset is missing its SHA-256 digest or has an invalid size.");
            return new PluginUpdate(version, tag, digest[7..], size);
        }
        return null;
    }

    public async Task StageAsync(PluginUpdate update, CancellationToken token)
    {
        if (update.Tag != $"v{update.Version}" || !TryVersion(update.Version.ToString(), out var version) ||
            version <= ActiveVersion || update.Size is <= 0 or > MaxPackageBytes)
            throw new ArgumentException("Invalid FleetLink update version.", nameof(update));

        Directory.CreateDirectory(root);
        var temporary = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        var download = Path.Combine(temporary, "plugin.zip");
        var unpacked = Path.Combine(temporary, "plugin");
        try
        {
            var url = $"https://github.com/{Repository}/releases/download/{update.Tag}/{Asset}";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await using (var input = await http.GetStreamAsync(url, timeout.Token).ConfigureAwait(false))
            await using (var output = File.Create(download))
            {
                byte[] buffer = new byte[65536];
                int count;
                long remaining = update.Size;
                while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    remaining -= count;
                    if (remaining < 0) throw new InvalidDataException("FleetLink download exceeded the published size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                }
                if (remaining != 0) throw new InvalidDataException("FleetLink download was incomplete.");
            }
            await using (var input = File.OpenRead(download))
            {
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
                if (!hash.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("FleetLink download did not match the release digest.");
            }

            Extract(download, unpacked);
            token.ThrowIfCancellationRequested();
            var destination = Path.Combine(root, version.ToString());
            if (Directory.Exists(destination))
                Directory.Delete(destination, true);
            Directory.Move(unpacked, destination);
            var selection = Path.Combine(temporary, "selected-version");
            File.WriteAllText(selection, version.ToString());
            File.Move(selection, Path.Combine(root, "selected-version"), true);
        }
        finally
        {
            Directory.Delete(temporary, true);
        }
    }

    public void Dispose()
    {
        http.Dispose();
        activeContext?.Unload();
        activeContext = null;
    }

    private static bool TryVersion(string text, out Version version)
    {
        if (Version.TryParse(text, out var parsed) && parsed.Build >= 0 && parsed.Revision == -1 &&
            parsed.ToString() == text)
        {
            version = parsed;
            return true;
        }
        version = new Version();
        return false;
    }

    private static void Extract(string archivePath, string target)
    {
        Directory.CreateDirectory(target);
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 32 || archive.Entries.Sum(entry => entry.Length) > 32 * 1024 * 1024)
            throw new InvalidDataException("FleetLink update has an unexpected size.");
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (name.Length == 0 || name[0] == '.' || !name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_'))
                throw new InvalidDataException("FleetLink update contains an invalid file name.");
            entry.ExtractToFile(Path.Combine(target, name));
        }

        if (!File.Exists(Path.Combine(target, EntryAssembly)))
            throw new InvalidDataException("FleetLink update is missing the plugin assembly.");
    }

    private IFleetLinkPlugin Load(string directory, string credentialFile)
    {
        var path = Path.Combine(directory, EntryAssembly);
        var context = new PluginLoadContext(path);
        try
        {
            var assembly = context.LoadFromAssemblyPath(path);
            var entry = assembly.GetType(EntryType, throwOnError: true)!;
            var plugin = (IFleetLinkPlugin)Activator.CreateInstance(entry, credentialFile)!;
            // Keep the context alive for dependencies loaded after the plugin opens.
            activeContext = context;
            return plugin;
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    private sealed class PluginLoadContext(string entryAssembly) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(entryAssembly);

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(IFleetLinkPlugin).Assembly.GetName().Name)
                return typeof(IFleetLinkPlugin).Assembly;
            var path = resolver.ResolveAssemblyToPath(name);
            return path is null ? null : LoadFromAssemblyPath(path);
        }
    }
}

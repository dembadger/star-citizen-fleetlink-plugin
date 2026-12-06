using System.Diagnostics;
using System.Text;

namespace FleetLink.Core;

internal sealed class GameLogFollower(Func<string?> overrideFolder, Action<string> diagnostic)
{
    private static readonly string[] Channels = ["LIVE", "PTU", "EPTU", "TECH-PREVIEW", "HOTFIX"];
    public event Action<string, long>? Line;
    public event Action? Reset;

    public async Task RunAsync(CancellationToken token)
    {
        string? current = null;
        DateTime created = default;
        long offset = 0;
        var pending = new List<byte>(256);
        bool oversized = false;
        var buffer = new byte[8192];

        while (!token.IsCancellationRequested)
        {
            try
            {
                var path = FindLog(overrideFolder());
                if (path is not null)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var creation = File.GetCreationTimeUtc(path);
                    if (current != path || created != creation || offset > stream.Length)
                    {
                        if (current is not null) Reset?.Invoke();
                        current = path;
                        created = creation;
                        offset = 0;
                        pending.Clear();
                        oversized = false;
                    }
                    stream.Position = offset;
                    int read = stream.Read(buffer);
                    for (int i = 0; i < read; i++)
                    {
                        byte value = buffer[i];
                        if (value == 10)
                        {
                            if (!oversized && LogFilter.Filter(Encoding.UTF8.GetString(pending.ToArray()).TrimEnd('\r')) is { } filtered)
                                Line?.Invoke(filtered, LogFilter.LineTimeMs(filtered) ?? 0);
                            pending.Clear();
                            oversized = false;
                        }
                        else if (pending.Count < 4096) pending.Add(value);
                        else oversized = true;
                    }
                    offset = stream.Position;
                    if (read == buffer.Length) continue;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                diagnostic(error.Message);
            }

            try { await Task.Delay(250, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
    }

    private static string? FindLog(string? folder)
    {
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var path = Path.Combine(folder, "Game.log");
            return File.Exists(path) ? path : null;
        }

        foreach (var process in Process.GetProcessesByName("StarCitizen"))
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is { } executable &&
                        Directory.GetParent(executable)?.Parent?.FullName is { } gameFolder)
                    {
                        var log = Path.Combine(gameFolder, "Game.log");
                        if (File.Exists(log)) return log;
                    }
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }

        var install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Roberts Space Industries", "StarCitizen");
        return Channels.Select(channel => Path.Combine(install, channel, "Game.log")).Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }
}

namespace FleetLink.Core;

/// <summary>
/// The filtered lines of the game's current Game.log, kept so every connection can start from the
/// game's present state. A service learns some things only once per game session (the shard, the
/// landing zone, which ship's voice channel the player joined), so on each (re)connect the lines
/// already sent, or older than the service's live window, go first as catch-up (state only, no
/// events); newer unsent lines follow as live, then live lines as the game writes them.
/// </summary>
internal sealed class ForwardingLog
{
    /// <summary>Plenty for a long session: the filter keeps only a few kinds of line.</summary>
    internal const int MaxLines = 20_000;

    private readonly object gate = new();
    private readonly List<(string Line, long WrittenMs)> lines = [];
    /// <summary>Lines are sent in order, so the sent ones are always the first <c>sent</c>.</summary>
    private int sent;
    private int universeSession;
    public int UniverseSession => Volatile.Read(ref universeSession);

    public Task FollowAsync(string? folder, CancellationToken token)
    {
        var follower = new GameLogFollower(() => folder, _ => { });
        follower.Line += Add;
        follower.Reset += Clear;
        return follower.RunAsync(token);
    }

    internal void Add(string line, long writtenMs)
    {
        if (line.Contains("<Join PU>", StringComparison.Ordinal)) Interlocked.Increment(ref universeSession);
        lock (gate)
        {
            lines.Add((line, writtenMs));
            if (lines.Count <= MaxLines) return;
            int drop = lines.Count - MaxLines;
            lines.RemoveRange(0, drop);
            sent = Math.Max(0, sent - drop);
        }
    }

    /// <summary>A new Game.log: the game restarted, so nothing before it describes the present.</summary>
    internal void Clear()
    {
        Interlocked.Increment(ref universeSession);
        lock (gate)
        {
            lines.Clear();
            sent = 0;
        }
    }

    /// <summary>
    /// For a new connection: every line up to the first one that is unsent and inside the live
    /// window. Later lines stay queued for <see cref="TakeLive"/>.
    /// </summary>
    internal List<(string Line, long WrittenMs)> TakeCatchUp(long nowMs, long liveWindowMs)
    {
        lock (gate)
        {
            int end = sent;
            while (end < lines.Count && nowMs - lines[end].WrittenMs >= liveWindowMs) end++;
            sent = end;
            return lines.GetRange(0, end);
        }
    }

    /// <summary>
    /// Up to <paramref name="max"/> unsent lines, oldest first. A line that waited past the live
    /// window is skipped: it is no longer news, and the next connection's catch-up has it.
    /// </summary>
    internal List<string> TakeLive(long nowMs, long liveWindowMs, int max)
    {
        var result = new List<string>();
        lock (gate)
        {
            while (sent < lines.Count && result.Count < max)
            {
                var (line, written) = lines[sent++];
                if (nowMs - written < liveWindowMs) result.Add(line);
            }
        }
        return result;
    }
}

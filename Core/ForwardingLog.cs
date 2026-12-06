using System.Threading.Channels;

namespace FleetLink.Core;

internal sealed class ForwardingLog
{
    private readonly Channel<string> pending = Channel.CreateBounded<string>(
        new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleWriter = true });
    private readonly long started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private int universeSession;
    public int UniverseSession => Volatile.Read(ref universeSession);

    public Task FollowAsync(string? folder, CancellationToken token)
    {
        var follower = new GameLogFollower(() => folder, _ => { });
        follower.Line += (line, _) =>
        {
            if (line.Contains("<Join PU>", StringComparison.Ordinal)) Interlocked.Increment(ref universeSession);
            if (LogFilter.LineTimeMs(line) is long time && time >= started)
                pending.Writer.TryWrite(line);
        };
        follower.Reset += () =>
        {
            Interlocked.Increment(ref universeSession);
            while (pending.Reader.TryRead(out _)) { }
        };
        return follower.RunAsync(token);
    }

    public string? Read()
    {
        var expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 10_000;
        while (pending.Reader.TryRead(out var line))
            if (LogFilter.LineTimeMs(line) >= expires) return line;
        return null;
    }
}
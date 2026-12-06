using System.Text.Json;

namespace FleetLink.Core;

internal sealed record WalletReport(long SinceAgoMs, long Balance, long Earned, long Spent);

internal sealed class WalletSession
{
    private const long MaxBalance = 1_000_000_000_000;
    private const long MaxChange = 10_000_000_000;
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private long started;
    private long? lastBalance;
    private WalletReport? current;
    private readonly List<(long At, long Net)> series = [];

    private int universeSession;

    public WalletReport? Update(bool enabled, long? balance, long now, int session)
    {
        if (!enabled || universeSession != session)
        {
            lastBalance = null;
            current = null;
            series.Clear();
            universeSession = session;
        }

        if (!enabled) return null;
        if (balance is not (> 0 and <= MaxBalance) || balance == lastBalance) return current;

        long next = balance.Value;
        long change = lastBalance is long prior ? next - prior : 0;
        if (current is null) started = now;
        if (Math.Abs(change) > MaxChange) change = 0;
        current = new WalletReport(now - started, next,
            Math.Min(MaxChange, (current?.Earned ?? 0) + Math.Max(0, change)),
            Math.Min(MaxChange, (current?.Spent ?? 0) + Math.Max(0, -change)));
        lastBalance = next;
        series.Add((now, current.Earned - current.Spent));
        if (series.Count > 240) series.RemoveAt(1);
        return current;
    }

    public object WithCurrentAge(WalletReport report, long now) => new
    {
        sinceAgoMs = now - started,
        balance = report.Balance,
        earned = report.Earned,
        spent = report.Spent,
        series = series.Select(point => new[] { now - point.At, point.Net }).ToArray()
    };
}

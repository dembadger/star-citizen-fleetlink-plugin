namespace FleetLink.Telemetry;

/// <summary>Caches the game credential for reconnects within this app session.</summary>
public sealed class TelemetryPassphraseSession(Func<bool, CancellationToken, Task<string?>> prompt)
{
    private readonly SemaphoreSlim _gate = new(1);
    private string? _passphrase;

    internal async Task<string?> RequestAsync(string? rejected, CancellationToken token)
    {
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_passphrase is not null && !string.Equals(_passphrase, rejected, StringComparison.Ordinal))
                    return _passphrase;
                _passphrase = null;
                var candidate = await prompt(rejected is not null, token).ConfigureAwait(false);
                if (candidate is not { Length: > 0 and <= 128 } ||
                    candidate.Any(c => c < ' ' || c > '~') || string.IsNullOrWhiteSpace(candidate))
                    return null;
                return _passphrase = candidate;
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
    }
}

namespace FleetLink.Telemetry;

/// <summary>Caches the game credential and optionally persists credentials accepted by the game.</summary>
public sealed class TelemetryPassphraseSession(Func<bool, CancellationToken, Task<string?>> prompt,
    Func<string?>? load = null, Action<string?>? save = null)
{
    private readonly SemaphoreSlim _gate = new(1);
    private string? _passphrase = load?.Invoke();
    private TaskCompletionSource _retry = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task RetryRequested => Volatile.Read(ref _retry).Task;

    public void RetryPrompt() =>
        Interlocked.Exchange(ref _retry, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    internal async Task MarkAcceptedAsync(string passphrase, CancellationToken token)
    {
        try { await _gate.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        try
        {
            if (_passphrase == passphrase) save?.Invoke(passphrase);
        }
        finally { _gate.Release(); }
    }

    internal async Task<string?> RequestAsync(string? rejected, CancellationToken token)
    {
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_passphrase is not null && !string.Equals(_passphrase, rejected, StringComparison.Ordinal))
                    return _passphrase;
                if (_passphrase is not null) save?.Invoke(null);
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

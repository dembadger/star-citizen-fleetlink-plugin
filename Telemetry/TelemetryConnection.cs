using System.Runtime.CompilerServices;
using FleetLink.Core.Wire;
using Grpc.Core;
using Grpc.Net.Client;

namespace FleetLink.Telemetry;

/// <summary>Optional per-attempt request bytes and headers for a game telemetry stream.</summary>
public sealed record TelemetryStreamCall(ReadOnlyMemory<byte> Request = default, Metadata? Headers = null);

public sealed class TelemetryConnection : IDisposable
{
    public const string DefaultAddress = "http://127.0.0.1:2942";

    private static readonly Marshaller<byte[]> Raw = Marshallers.Create<byte[]>(bytes => bytes, bytes => bytes);
    private static readonly Method<byte[], byte[]> StreamMethod = new(MethodType.ServerStreaming,
        GameTelemetryService.Descriptor.FullName, "TelemetryStream", Raw, Raw);
    private static readonly TimeSpan MinimumRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumRetry = TimeSpan.FromSeconds(15);

    private readonly GrpcChannel _channel;
    private readonly GameTelemetryService.GameTelemetryServiceClient _client;
    private readonly Func<CancellationToken, ValueTask<TelemetryStreamCall>>? _prepareStream;
    private readonly string _authority;
    private readonly TelemetryPassphraseSession? _passphrases;
    private int _reading;
    private int _disposed;

    public event Action<string>? StatusChanged;
    public event Action? StreamEnded;

    public TelemetryConnection(string address = DefaultAddress,
        Func<CancellationToken, ValueTask<TelemetryStreamCall>>? prepareStream = null,
        TelemetryPassphraseSession? passphrases = null)
    {
        var endpoint = new Uri(address);
        _authority = endpoint.Authority;
        _passphrases = endpoint.IsLoopback ? passphrases : null;
        _channel = GrpcChannel.ForAddress(address);
        _client = new(_channel);
        _prepareStream = prepareStream;
    }

    public async Task<IReadOnlyList<TriggerableAction>> ListActionsAsync(CancellationToken token)
    {
        using var call = _client.ListTriggerableActionsAsync(new ListTriggerableActionsRequest(),
            deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: token);
        var response = await call.ResponseAsync.ConfigureAwait(false);
        return response.Actions.OrderBy(action => action.Category).ThenBy(action => action.ActionName).ToArray();
    }

    public async IAsyncEnumerable<byte[]> ReadRawFramesAsync(
        [EnumeratorCancellation] CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new InvalidOperationException("This telemetry connection already has a stream reader.");

        var delay = MinimumRetry;
        string? passphrase = null;
        bool dismissed = false;
        Task? retryPrompt = null;
        try
        {
            while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                StatusChanged?.Invoke($"Connecting to telemetry at {_authority}…");
                var (call, error) = await OpenAsync(passphrase, token).ConfigureAwait(false);
                using (call)
                {
                    bool receivedData = false;
                    if (call is not null)
                    {
                        StatusChanged?.Invoke("Connected · waiting for game data");
                        while (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                        {
                            var result = await NextAsync(call.ResponseStream, token).ConfigureAwait(false);
                            error = result.Error;
                            if (!result.HasFrame) break;
                            if (!receivedData)
                            {
                                receivedData = true;
                                if (passphrase is not null && _passphrases is not null && !token.IsCancellationRequested)
                                    await _passphrases.MarkAcceptedAsync(passphrase, token).ConfigureAwait(false);
                                delay = MinimumRetry;
                                StatusChanged?.Invoke("Streaming telemetry");
                            }
                            yield return call.ResponseStream.Current;
                        }
                    }
                }

                StreamEnded?.Invoke();
                if (token.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) break;
                if (_passphrases is not null && error is (nameof(StatusCode.Unauthenticated) or nameof(StatusCode.PermissionDenied)))
                {
                    if (!dismissed)
                    {
                        retryPrompt = _passphrases.RetryRequested;
                        StatusChanged?.Invoke(passphrase is null ? "Game telemetry passphrase required" : "Game telemetry passphrase rejected");
                        var next = await _passphrases.RequestAsync(passphrase, token).ConfigureAwait(false);
                        if (token.IsCancellationRequested) break;
                        passphrase = next;
                        dismissed = next is null;
                        if (!dismissed) continue;
                    }
                    StatusChanged?.Invoke("Game passphrase required · retry from FleetLink settings");
                }
                else
                {
                    passphrase = null;
                    dismissed = false;
                    StatusChanged?.Invoke(error is null
                        ? "Telemetry stream ended · retrying"
                        : $"Telemetry unavailable · retrying ({error})");
                }
                try
                {
                    if (dismissed && retryPrompt is not null)
                    {
                        await retryPrompt.WaitAsync(delay, token).ConfigureAwait(false);
                        dismissed = false;
                        delay = MinimumRetry;
                        continue;
                    }
                    await Task.Delay(delay, token).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, MaximumRetry.TotalSeconds));
            }
        }
        finally
        {
            try { StreamEnded?.Invoke(); StatusChanged?.Invoke("Telemetry stopped"); }
            finally { Interlocked.Exchange(ref _reading, 0); }
        }
    }

    private async ValueTask<(AsyncServerStreamingCall<byte[]>? Call, string? Error)> OpenAsync(string? passphrase, CancellationToken token)
    {
        try
        {
            var request = _prepareStream is null ? new TelemetryStreamCall() : await _prepareStream(token).ConfigureAwait(false);
            var headers = request.Headers;
            if (passphrase is not null)
            {
                headers = new Metadata();
                if (request.Headers is not null)
                    foreach (var entry in request.Headers)
                        if (!string.Equals(entry.Key, "authorization", StringComparison.OrdinalIgnoreCase)) headers.Add(entry);
                headers.Add("authorization", "Bearer " + passphrase);
            }
            var call = _channel.CreateCallInvoker().AsyncServerStreamingCall(StreamMethod, null,
                new CallOptions(headers: headers, cancellationToken: token), request.Request.ToArray());
            return (call, null);
        }
        catch (Exception error)
        {
            // Report only the error kind. Game authorization material can be present in request details.
            return (null, ErrorKind(error));
        }
    }

    private static async Task<(bool HasFrame, string? Error)> NextAsync(IAsyncStreamReader<byte[]> stream, CancellationToken token)
    {
        try { return (await stream.MoveNext(token).ConfigureAwait(false), null); }
        catch (RpcException error) { return (false, ErrorKind(error)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return (false, null); }
    }

    private static string ErrorKind(Exception error) =>
        error is RpcException rpc ? rpc.StatusCode.ToString() : error.GetType().Name;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _channel.Dispose();
    }
}

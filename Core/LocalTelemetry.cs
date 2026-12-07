using System.Runtime.CompilerServices;
using FleetLink.Core.Wire;
using Grpc.Core;
using Grpc.Net.Client;

namespace FleetLink.Core;

public static class LocalTelemetry
{
    public static async IAsyncEnumerable<TelemetryStreamResponse> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken, string address = "http://127.0.0.1:2942")
    {
        using var channel = GrpcChannel.ForAddress(address);
        var client = new GameTelemetryService.GameTelemetryServiceClient(channel);
        while (!cancellationToken.IsCancellationRequested)
        {
            using var call = client.TelemetryStream(new TelemetryStreamRequest(), cancellationToken: cancellationToken);
            while (await ReadNextAsync(call.ResponseStream, cancellationToken).ConfigureAwait(false))
                yield return call.ResponseStream.Current;

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ReadNextAsync(IAsyncStreamReader<TelemetryStreamResponse> stream, CancellationToken token)
    {
        try { return await stream.MoveNext(token).ConfigureAwait(false); }
        catch (RpcException) when (!token.IsCancellationRequested) { return false; }
    }
}

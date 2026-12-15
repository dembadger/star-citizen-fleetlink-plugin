using System.Runtime.CompilerServices;
using FleetLink.Core.Wire;
using FleetLink.Telemetry;

namespace FleetLink.Core;

public static class LocalTelemetry
{
    public static async IAsyncEnumerable<TelemetryStreamResponse> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken, string address = TelemetryConnection.DefaultAddress)
    {
        using var connection = new TelemetryConnection(address);
        await foreach (var payload in connection.ReadRawFramesAsync(cancellationToken).ConfigureAwait(false))
            if (TelemetryDecoder.TryDecode(payload, out var frame)) yield return frame;
    }
}

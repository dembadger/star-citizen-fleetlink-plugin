using System.Runtime.CompilerServices;
using FleetLink.Core.Wire;

namespace FleetLink.Telemetry;

/// <summary>Decodes local game payloads without applying display or forwarding policy.</summary>
public static class TelemetryDecoder
{
    public static TelemetryStreamResponse Decode(ReadOnlySpan<byte> payload) =>
        TelemetryStreamResponse.Parser.ParseFrom(payload);

    public static async IAsyncEnumerable<TelemetryStreamResponse> DecodeFrames(
        IAsyncEnumerable<ReadOnlyMemory<byte>> input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var frame in input.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return Decode(frame.Span);
    }
}

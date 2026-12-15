using System.Diagnostics.CodeAnalysis;
using Google.Protobuf;
using System.Runtime.CompilerServices;
using FleetLink.Core.Wire;

namespace FleetLink.Telemetry;

/// <summary>Decodes local game payloads without applying display or forwarding policy.</summary>
public static class TelemetryDecoder
{
    public static TelemetryStreamResponse Decode(ReadOnlySpan<byte> payload) =>
        TelemetryStreamResponse.Parser.ParseFrom(payload);

    public static bool TryDecode(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out TelemetryStreamResponse? frame)
    {
        try { frame = Decode(payload); return true; }
        catch (InvalidProtocolBufferException) { frame = null; return false; }
    }

    public static async IAsyncEnumerable<TelemetryStreamResponse> DecodeFrames(
        IAsyncEnumerable<ReadOnlyMemory<byte>> input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var frame in input.WithCancellation(cancellationToken).ConfigureAwait(false))
            if (TryDecode(frame.Span, out var decoded)) yield return decoded;
    }
}

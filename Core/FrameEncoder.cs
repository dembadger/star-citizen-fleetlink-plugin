using System.Text.Json.Nodes;
using FleetLink.Core.Wire;
using Google.Protobuf;

namespace FleetLink.Core;

internal sealed class FrameEncoder(TelemetrySettings settings)
{
    private static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default.WithPreserveProtoFieldNames(true));
    private readonly string[][] strips = settings.Strip.Concat(["force_feedback", "turret", "actor.state.uec_balance"])
        .Select(path => path.Split('.')).ToArray();

    public (string Snapshot, string? Event) Encode(TelemetryStreamResponse frame)
    {
        var filtered = JsonNode.Parse(Formatter.Format(frame))!.AsObject();
        foreach (var path in strips)
        {
            JsonObject? field = filtered;
            foreach (var segment in path.AsSpan(0, path.Length - 1))
                field = field?[segment] as JsonObject;
            field?.Remove(path[^1]);
        }

        string? eventFrame = null;
        if (filtered["events"]?["events"] is JsonArray { Count: > 0 })
            eventFrame = filtered.ToJsonString();
        filtered.Remove("events");
        return (filtered.ToJsonString(), eventFrame);
    }
}

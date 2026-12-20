using System.Text.Json;

namespace FleetLink.Core;

public sealed record TelemetrySettings(Uri Url, int Protocol, bool Compress, bool SendFrames, string[] Strip,
    int SendIntervalMs, int SameIntervalMs, int SpawnGraceMs, int ReconnectMaxMs, int MaxMessageBytes,
    int MaxMessagesPerSecond)
{
    public bool SendFilteredGameLog { get; init; }
    public bool SendWallet { get; init; }
    public bool SendQuantumArrivals { get; init; }
    /// <summary>Log lines older than this are catch-up (state only) rather than live.</summary>
    public int LogLiveWindowMs { get; init; } = 300_000;
    public int MaxLogLinesPerMessage { get; init; } = 500;
}

public sealed partial class PairingClient
{
    private static TelemetrySettings? ReadTelemetry(JsonElement manifest, Uri api)
    {
        if (!manifest.TryGetProperty("telemetry", out var telemetry)) return null;

        var expectedScheme = api.Scheme == "https" ? "wss" : "ws";
        var url = new Uri(Required(telemetry, "url"), UriKind.Absolute);
        if (url.Scheme != expectedScheme || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
            !SameOrigin(api, new UriBuilder(url) { Scheme = api.Scheme, Port = url.Port }.Uri))
            throw new InvalidDataException("The telemetry endpoint must use the displayed API host.");

        var protocol = telemetry.GetProperty("protocol").GetInt32();
        if (protocol != 2 || Required(telemetry, "auth") != "bearer")
            throw new InvalidDataException("This service uses an unsupported FleetLink telemetry protocol.");

        var timing = telemetry.GetProperty("timing");
        var limits = telemetry.GetProperty("limits");
        var streams = telemetry.GetProperty("streams");
        var frames = streams.GetProperty("frames");
        // The arrival formatter implements the canonical log filter through version 3.
        var sendArrivals = streams.TryGetProperty("log", out var log) && log.ValueKind == JsonValueKind.Object &&
            log.TryGetProperty("send", out var send) && send.ValueKind == JsonValueKind.True &&
            log.TryGetProperty("filterVersion", out var version) && version.ValueKind == JsonValueKind.Number &&
            version.TryGetInt32(out int supported) && supported is > 0 and <= 3;
        return new TelemetrySettings(url, protocol,
            telemetry.TryGetProperty("compression", out var compression) &&
            compression.EnumerateArray().Any(entry => entry.GetString() == "permessage-deflate"),
            frames.GetProperty("send").GetBoolean(),
            frames.GetProperty("strip").EnumerateArray().Select(entry => entry.GetString() ??
                throw new InvalidDataException("Invalid frame filter.")).ToArray(),
            Positive(timing, "sendIntervalMs"), Positive(timing, "sameIntervalMs"),
            Positive(timing, "spawnGraceMs"), Positive(timing, "reconnectMaxMs"),
            Positive(limits, "maxMessageBytes"), Positive(limits, "maxMessagesPerSecond")) {
            SendQuantumArrivals = sendArrivals,
            SendFilteredGameLog = sendArrivals,
            SendWallet = streams.TryGetProperty("wallet", out var wallet) && wallet.ValueKind == JsonValueKind.Object &&
                wallet.TryGetProperty("send", out var sendWallet) && sendWallet.ValueKind == JsonValueKind.True,
            LogLiveWindowMs = Optional(timing, "logLiveWindowMs", 300_000),
            MaxLogLinesPerMessage = Optional(limits, "maxLogLinesPerMessage", 500)
        };
    }

    private static int Optional(JsonElement parent, string key, int fallback) =>
        parent.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int number) && number > 0 ? number : fallback;

    private static int Positive(JsonElement parent, string key)
    {
        var number = parent.GetProperty(key).GetInt32();
        return number > 0 ? number : throw new InvalidDataException($"Invalid telemetry setting {key}.");
    }
}

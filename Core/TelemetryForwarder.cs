using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FleetLink.Core.Wire;

namespace FleetLink.Core;

public enum ForwardingState { WaitingForTelemetry, Connecting, Sharing, AnotherSource, Retrying, Disabled, Revoked, FleetEnded }

public sealed class TelemetryForwarder(PairingClient client)
{
    public async Task RunAsync(PairedMember member, IAsyncEnumerable<TelemetryStreamResponse> input,
        IProgress<ForwardingState> status, Func<string> stopReason, CancellationToken token, string? fleetId = null, Func<DateTimeOffset?>? readArrival = null,
        Func<bool>? shareWallet = null, string? gameLogFolder = null, bool followGameLog = false)
    {
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(token);
        var frames = new LatestFrames();
        var wallet = new WalletSession();
        var log = followGameLog ? new ForwardingLog() : null;
        var logReader = log is null ? Task.CompletedTask : Task.Run(() => log.FollowAsync(gameLogFolder, capture.Token));
        var reader = ReadAsync(input, frames, capture.Token);
        int delayMs = 1000;
        var settings = fleetId is null ? member.Service.Telemetry : null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (settings is null)
                    {
                        var fresh = await client.DiscoverAsync(member.Service.Server.AbsoluteUri, token).ConfigureAwait(false);
                        if (!PairingClient.SameOrigin(member.Service.Api, fresh.Api))
                            throw new InvalidDataException("The service API host changed. Unpair and pair again.");
                        settings = fresh.Telemetry ?? throw new InvalidDataException("This service does not advertise telemetry.");
                        if (fleetId is not null)
                        {
                            if (fresh.FleetDiscovery?.TelemetryBase is not { } endpoint)
                            {
                                status.Report(ForwardingState.FleetEnded);
                                return;
                            }
                            if (fleetId.Length is 0 or > 128 || !fleetId.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
                                throw new InvalidDataException("Invalid fleet identifier.");
                            settings = settings with { Url = new Uri(endpoint, fleetId + "/agent") };
                        }
                    }
                    if (!settings.SendFrames)
                    {
                        status.Report(ForwardingState.Disabled);
                        return;
                    }

                    status.Report(ForwardingState.WaitingForTelemetry);
                    while (!frames.IsFresh(settings.SpawnGraceMs))
                    {
                        if (reader.IsCompleted)
                        {
                            await reader.ConfigureAwait(false);
                            return;
                        }
                        await Task.Delay(50, token).ConfigureAwait(false);
                    }

                    status.Report(ForwardingState.Connecting);
                    var result = await ShareAsync(member.Token, settings, frames, status, stopReason, token, fleetId is not null, fleetId is not null ? readArrival : null,
                        wallet, shareWallet, log).ConfigureAwait(false);
                    if (result is ForwardingState.Revoked or ForwardingState.FleetEnded)
                    {
                        status.Report(result.Value);
                        return;
                    }
                    if (result is null)
                    {
                        delayMs = 1000;
                        continue;
                    }
                    status.Report(result.Value);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error) when (error is HttpRequestException or WebSocketException or
                    OperationCanceledException or InvalidDataException or JsonException or TimeoutException)
                {
                    status.Report(ForwardingState.Retrying);
                }

                int limit = settings?.ReconnectMaxMs ?? 30000;
                await Task.Delay(Math.Min(delayMs, limit), token).ConfigureAwait(false);
                delayMs = (int)Math.Min(delayMs * 2L, limit);
                settings = null;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await capture.CancelAsync().ConfigureAwait(false);
            await logReader.ConfigureAwait(false);
            try { await reader.ConfigureAwait(false); }
            catch (OperationCanceledException) when (capture.IsCancellationRequested) { }
            catch (Grpc.Core.RpcException error) when (capture.IsCancellationRequested && error.StatusCode == Grpc.Core.StatusCode.Cancelled) { }
        }
    }

    private static async Task ReadAsync(IAsyncEnumerable<TelemetryStreamResponse> input, LatestFrames frames, CancellationToken token)
    {
        await foreach (var frame in input.WithCancellation(token).ConfigureAwait(false))
            frames.Add(frame);
    }

    private static async Task<ForwardingState?> ShareAsync(string credential, TelemetrySettings settings,
        LatestFrames frames, IProgress<ForwardingState> status, Func<string> stopReason, CancellationToken token, bool fleetOnly, Func<DateTimeOffset?>? readArrival, WalletSession wallet, Func<bool>? shareWallet, ForwardingLog? log)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        socket.Options.SetRequestHeader("Authorization", "Bearer " + credential);
        if (settings.Compress) socket.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
        using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(12));
            try { await socket.ConnectAsync(settings.Url, connectTimeout.Token).ConfigureAwait(false); }
            catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Unauthorized)
            {
                return ForwardingState.Revoked;
            }
            catch (WebSocketException) when (fleetOnly && socket.HttpStatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                return ForwardingState.FleetEnded;
            }
            catch (WebSocketException) when (socket.HttpStatusCode == HttpStatusCode.Conflict)
            {
                return ForwardingState.AnotherSource;
            }
        }

        var sent = new Queue<long>();
        async Task<bool> Send(string message, CancellationToken sendToken)
        {
            var payload = Encoding.UTF8.GetBytes(message);
            if (payload.Length > settings.MaxMessageBytes) return false;
            await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, sendToken).ConfigureAwait(false);
            sent.Enqueue(Environment.TickCount64);
            return true;
        }

        var hello = JsonSerializer.Serialize(new { type = "hello", agent = "fleetlink-forwarder", version = typeof(TelemetryForwarder).Assembly.GetName().Version!.ToString(3), protocol = settings.Protocol });
        if (!await Send(hello, token).ConfigureAwait(false))
            throw new InvalidDataException("The service message limit is too small.");

        using var listen = new CancellationTokenSource();
        using (var welcomeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            welcomeTimeout.CancelAfter(TimeSpan.FromSeconds(12));
            var welcome = await ReadTypeAsync(socket, welcomeTimeout.Token).ConfigureAwait(false);
            if (welcome != "welcome") return Disconnected(socket);
        }

        var receive = MonitorAsync(socket, listen.Token);
        if (log is not null && settings.SendFilteredGameLog)
            await SendCatchUpAsync(log, settings, Send, token).ConfigureAwait(false);
        var encoder = new FrameEncoder(settings);
        long lastFrameAt = 0;
        long lastActivityAt = Environment.TickCount64;
        string? previous = null;
        string? bye = null;
        WalletReport? lastWallet = null;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(15));
            while (!token.IsCancellationRequested && !receive.IsCompleted)
            {
                if (!frames.IsFresh(settings.SpawnGraceMs))
                {
                    bye = "not_spawned";
                    return null;
                }

                long now = Environment.TickCount64;
                while (sent.TryPeek(out long sentAt) && now - sentAt >= 1000) sent.Dequeue();
                var report = wallet.Update(!fleetOnly && settings.SendWallet && shareWallet?.Invoke() == true,
                    frames.ReadBalance(), now, log?.UniverseSession ?? 0);
                if (previous is not null && sent.Count < settings.MaxMessagesPerSecond && report != lastWallet &&
                    await Send(JsonSerializer.Serialize(new { type = "wallet", wallet = report is null ? null : wallet.WithCurrentAge(report, now) },
                        WalletSession.JsonOptions), token).ConfigureAwait(false))
                    lastWallet = report;

                if (sent.Count < settings.MaxMessagesPerSecond)
                {
                    var (snapshot, eventFrame) = frames.Get();
                    if (eventFrame is not null)
                    {
                        var encoded = encoder.Encode(eventFrame);
                        if (encoded.Event is not null && await Send(Wrap(encoded.Event), token).ConfigureAwait(false))
                        {
                            if (previous is null) status.Report(ForwardingState.Sharing);
                            previous = encoded.Snapshot;
                            lastFrameAt = lastActivityAt = Environment.TickCount64;
                        }
                    }
                    else if (snapshot is not null && (previous is null || now - lastFrameAt >= settings.SendIntervalMs))
                    {
                        var encoded = encoder.Encode(snapshot).Snapshot;
                        if (encoded != previous && await Send(Wrap(encoded), token).ConfigureAwait(false))
                        {
                            if (previous is null) status.Report(ForwardingState.Sharing);
                            previous = encoded;
                            lastFrameAt = lastActivityAt = Environment.TickCount64;
                        }
                        else if (encoded == previous && now - lastActivityAt >= settings.SameIntervalMs &&
                            await Send("""{"type":"same"}""", token).ConfigureAwait(false))
                        {
                            lastActivityAt = Environment.TickCount64;
                        }
                    }
                }

                if (previous is not null && sent.Count < settings.MaxMessagesPerSecond && settings.SendFilteredGameLog &&
                    log?.TakeLive(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), settings.LogLiveWindowMs, LogBatch(settings)) is { Count: > 0 } lines)
                {
                    await Send(JsonSerializer.Serialize(new { type = "log", lines }), token).ConfigureAwait(false);
                }

                if (log is null && previous is not null && sent.Count < settings.MaxMessagesPerSecond && readArrival?.Invoke() is { } arrival &&
                    settings.SendQuantumArrivals && DateTimeOffset.UtcNow - arrival <= TimeSpan.FromSeconds(10))
                {
                    string timestamp = arrival.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
                    await Send(JsonSerializer.Serialize(new { type = "log", lines = new[] { $"<{timestamp}> [Notice] <Quantum Drive Arrived>" } }), token)
                        .ConfigureAwait(false);
                }

                await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
            }
            if (token.IsCancellationRequested) bye = stopReason();
            else return await receive.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            bye = stopReason();
        }
        finally
        {
            if (bye is not null && socket.State == WebSocketState.Open)
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    while (sent.Count >= settings.MaxMessagesPerSecond && sent.TryPeek(out var last))
                    {
                        await Task.Delay((int)Math.Max(0, 1000 - (Environment.TickCount64 - last)), shutdown.Token).ConfigureAwait(false);
                        sent.Dequeue();
                    }
                    await Send(JsonSerializer.Serialize(new { type = "bye", reason = bye }), shutdown.Token).ConfigureAwait(false);
                    await Task.WhenAny(receive, Task.Delay(300, shutdown.Token)).ConfigureAwait(false);
                }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
            }
            await listen.CancelAsync().ConfigureAwait(false);
            try { await receive.ConfigureAwait(false); }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or JsonException or InvalidDataException) { }
        }
        return null;
    }

    /// <summary>Live lines per message: they arrive a few at a time; this many fit any message limit.</summary>
    private static int LogBatch(TelemetrySettings settings) =>
        Math.Max(1, Math.Min(settings.MaxLogLinesPerMessage, settings.MaxMessageBytes / 4096));

    /// <summary>
    /// The game's present state for a new connection: this Game.log's lines that were sent before or
    /// are older than the live window, as catch-up. Each message says how long ago its newest line
    /// was written, so the service can tell a log the game stopped writing from a live one.
    /// </summary>
    private static async Task SendCatchUpAsync(ForwardingLog log, TelemetrySettings settings,
        Func<string, CancellationToken, Task<bool>> send, CancellationToken token)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var lines = log.TakeCatchUp(now, settings.LogLiveWindowMs);
        var chunk = new List<string>();
        long newest = 0;
        int bytes = 0;
        async Task Flush()
        {
            if (chunk.Count == 0) return;
            await send(JsonSerializer.Serialize(new { type = "log", lines = chunk, catchUp = true, ageMs = Math.Max(0, now - newest) }), token)
                .ConfigureAwait(false);
            chunk.Clear();
            newest = 0;
            bytes = 0;
            // Stay well inside the service's message rate.
            await Task.Delay(1000 / Math.Max(1, settings.MaxMessagesPerSecond / 4), token).ConfigureAwait(false);
        }
        foreach (var (line, written) in lines)
        {
            int size = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(line)) + 1;
            if (chunk.Count >= settings.MaxLogLinesPerMessage || bytes + size > settings.MaxMessageBytes - 256) await Flush().ConfigureAwait(false);
            chunk.Add(line);
            newest = Math.Max(newest, written);
            bytes += size;
        }
        await Flush().ConfigureAwait(false);
    }

    private static string Wrap(string json) => """{"type":"frame","frame":""" + json + "}";

    private static ForwardingState Disconnected(ClientWebSocket socket) =>
        (int?)socket.CloseStatus switch
        {
            4001 => ForwardingState.Revoked,
            4003 => ForwardingState.FleetEnded,
            _ => ForwardingState.Retrying,
        };

    private static async Task<ForwardingState> MonitorAsync(ClientWebSocket socket, CancellationToken token)
    {
        while (true)
        {
            var type = await ReadTypeAsync(socket, token).ConfigureAwait(false);
            if (type is null or "error") return Disconnected(socket);
        }
    }

    private static async Task<string?> ReadTypeAsync(ClientWebSocket socket, CancellationToken token)
    {
        byte[] buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > 65536)
                throw new InvalidDataException("Invalid FleetLink response.");
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            return json.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString() : "";
        }
    }

    private sealed class LatestFrames
    {
        private readonly object gate = new();
        private readonly Queue<TelemetryStreamResponse> events = new();
        private TelemetryStreamResponse? latest;
        private long lastAt;

        public void Add(TelemetryStreamResponse frame)
        {
            lock (gate)
            {
                if (frame.Events?.Events.Count > 0)
                {
                    if (events.Count == 64) events.Dequeue();
                    events.Enqueue(frame);
                }
                latest = frame;
                lastAt = Environment.TickCount64;
            }
        }

        public long? ReadBalance()
        {
            lock (gate) return latest?.Actor?.State?.UecBalance;
        }

        public bool IsFresh(int graceMs)
        {
            lock (gate)
            {
                bool fresh = latest is not null && Environment.TickCount64 - lastAt < graceMs;
                if (!fresh) events.Clear();
                return fresh;
            }
        }

        public (TelemetryStreamResponse? Snapshot, TelemetryStreamResponse? Event) Get()
        {
            lock (gate) return (latest, events.TryDequeue(out var frame) ? frame : null);
        }
    }
}

using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FleetLink.Core;
using FleetLink.Core.Wire;
using FleetLink.Telemetry;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class ForwardingCheck
{
    private static async Task CheckStreamReconnect(string address, CancellationToken token)
    {
        int prepared = 0;
        using var connection = new TelemetryConnection(address, _ =>
        {
            int attempt = ++prepared;
            return ValueTask.FromResult(new TelemetryStreamCall(new byte[] { 8, (byte)attempt },
                new Grpc.Core.Metadata { { "x-fixture-attempt", attempt.ToString() } }));
        });
        async IAsyncEnumerable<ReadOnlyMemory<byte>> RawFrames()
        {
            await foreach (var frame in connection.ReadRawFramesAsync(token)) yield return frame;
        }
        await using var stream = TelemetryDecoder.DecodeFrames(RawFrames(), token).GetAsyncEnumerator(token);
        Ensure(await stream.MoveNextAsync() && stream.Current.Actor.State.UecBalance == 1,
            "The shared decoder must skip a malformed payload and keep reading.");
        Ensure(await stream.MoveNextAsync() && stream.Current.Actor.State.UecBalance == 2 && prepared == 2,
            "The shared connection must reconnect after a clean stream end and prepare a fresh request.");
    }

    private static async Task CheckPassphrase(string address, CancellationToken token)
    {
        int prompts = 0;
        var session = new TelemetryPassphraseSession((rejected, _) =>
        {
            prompts++;
            Ensure(rejected == (prompts == 2), "Only the rejected passphrase should trigger a replacement prompt");
            return Task.FromResult<string?>(prompts == 1 ? "fixture-one" : "fixture-two");
        });
        TelemetryConnection Connect(string mode) => new(address, _ => ValueTask.FromResult(
            new TelemetryStreamCall(Headers: new Grpc.Core.Metadata { { "x-fixture-auth", mode } })), session);

        using (var legacy = Connect("legacy"))
        await using (var legacyFrames = legacy.ReadRawFramesAsync(token).GetAsyncEnumerator(token))
        {
            Ensure(await legacyFrames.MoveNextAsync() && prompts == 0, "LIVE and simulator streams must remain anonymous");
        }
        using var ptu = Connect("ptu");
        await using var frames = ptu.ReadRawFramesAsync(token).GetAsyncEnumerator(token);
        Ensure(await frames.MoveNextAsync() && prompts == 1, "PTU must prompt after authentication is requested");
        Ensure(await frames.MoveNextAsync() && prompts == 2, "A regenerated PTU passphrase must prompt for its replacement");
    }

    private static void CheckForwardingLog()
    {
        const long window = 300_000;
        long now = 10_000_000;
        var log = new ForwardingLog();
        log.Add("old", now - 600_000);
        log.Add("recent", now - 1_000);
        var first = log.TakeCatchUp(now, window);
        Ensure(first.Count == 1 && first[0].Line == "old", "Only lines older than the live window are catch-up on a first connection");
        Ensure(log.TakeLive(now, window, 10) is ["recent"], "Recent unsent lines must go live");
        log.Add("next", now + 5);
        log.Add("after", now + 6);
        Ensure(log.TakeLive(now + 10, window, 1) is ["next"], "Live lines must respect the batch size");
        var again = log.TakeCatchUp(now + 20, window);
        Ensure(again.Select(entry => entry.Line).SequenceEqual(["old", "recent", "next"]),
            "A reconnect must replay every line already sent as catch-up");
        Ensure(log.TakeLive(now + 20, window, 10) is ["after"], "An unsent recent line stays live across a reconnect");
        log.Add("stale", now - window - 1);
        Ensure(log.TakeLive(now + 30, window, 10).Count == 0, "A line that waited past the live window must not go live");
        Ensure(log.TakeCatchUp(now + 40, window).Count == 5, "A skipped stale line still belongs to the next catch-up");
        int session = log.UniverseSession;
        log.Clear();
        Ensure(log.UniverseSession != session && log.TakeCatchUp(now, window).Count == 0, "A new Game.log starts empty");
        for (int i = 0; i < ForwardingLog.MaxLines + 5; i++) log.Add("line " + i, now - 600_000);
        var capped = log.TakeCatchUp(now, window);
        Ensure(capped.Count == ForwardingLog.MaxLines && capped[0].Line == "line 5", "The buffer keeps the newest lines");
    }

    private static async Task WriteGrpcFrame(HttpContext context, byte[] payload)
    {
        byte[] message = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), payload.Length);
        payload.CopyTo(message, 5);
        await context.Response.Body.WriteAsync(message, context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    }

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var outgoing = Channel.CreateUnbounded<TelemetryStreamResponse>();
        var localStreamsEnded = Channel.CreateUnbounded<bool>();
        var received = Channel.CreateUnbounded<JsonElement>();
        var states = Channel.CreateUnbounded<ForwardingState>();
        var closeAsRevoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.IPv6Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        await using var app = builder.Build();
        app.UseWebSockets();
        int preparedRequests = 0;
        int authenticatedStreams = 0;
        app.MapPost("/sc.game.telemetry.v1.GameTelemetryService/TelemetryStream", async context =>
        {
            context.Response.ContentType = "application/grpc";
            context.Response.DeclareTrailer("grpc-status");
            if (context.Request.Headers.TryGetValue("x-fixture-auth", out var mode))
            {
                var supplied = context.Request.Headers.Authorization.ToString();
                if (mode == "legacy") Ensure(supplied == "", "Anonymous stream received a passphrase");
                if (mode == "ptu" && supplied != (authenticatedStreams == 0 ? "Bearer fixture-one" : "Bearer fixture-two"))
                {
                    context.Response.AppendTrailer("grpc-status", "16");
                    return;
                }
                if (mode == "ptu") authenticatedStreams++;
                await WriteGrpcFrame(context, new TelemetryStreamResponse().ToByteArray());
                context.Response.AppendTrailer("grpc-status", "0");
                return;
            }

            if (context.Request.Headers.TryGetValue("x-fixture-attempt", out var attemptHeader))
            {
                int request = Interlocked.Increment(ref preparedRequests);
                Ensure(attemptHeader == request.ToString(), "Request metadata was not refreshed on reconnect.");
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body, context.RequestAborted);
                Ensure(body.ToArray().AsSpan(5).SequenceEqual(new byte[] { 8, (byte)request }), "Custom stream request bytes were lost.");
                await WriteGrpcFrame(context, [0x80]);
                await WriteGrpcFrame(context, new TelemetryStreamResponse
                {
                    Actor = new ActorFrame { State = new ActorState { UecBalance = request } },
                }.ToByteArray());
                context.Response.AppendTrailer("grpc-status", "0");
                return;
            }
            try
            {
                await foreach (var frame in outgoing.Reader.ReadAllAsync(context.RequestAborted))
                    await WriteGrpcFrame(context, frame.ToByteArray());
                context.Response.AppendTrailer("grpc-status", "0");
            }
            finally
            {
                localStreamsEnded.Writer.TryWrite(true);
            }
        });

        int attempts = 0;
        app.MapGet("/{**streamPath}", async context =>
        {
            if (context.Request.Headers.Authorization != "Bearer test-token" || context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = 403;
                return;
            }
            int attempt = Interlocked.Increment(ref attempts);
            Ensure(context.Request.Path == (attempt <= 2 ? "/fleet/alpha/agent" : "/stream"), "Wrong telemetry audience.");
            if (attempt == 1)
            {
                context.Response.StatusCode = 409;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync(Encoding.UTF8.GetBytes("""{"type":"welcome","protocol":2}"""),
                WebSocketMessageType.Text, true, context.RequestAborted);
            byte[] buffer = new byte[16384];
            while (!context.RequestAborted.IsCancellationRequested)
            {
                var reading = socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted).AsTask();
                if (await Task.WhenAny(reading, closeAsRevoked.Task) == closeAsRevoked.Task)
                {
                    await socket.CloseOutputAsync((WebSocketCloseStatus)4001, "revoked", context.RequestAborted);
                    return;
                }
                var result = await reading;
                if (result.MessageType == WebSocketMessageType.Close) return;
                Ensure(result.EndOfMessage, "Unexpected fragmented client frame");
                using var document = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                await received.Writer.WriteAsync(document.RootElement.Clone(), context.RequestAborted);
                if (document.RootElement.GetProperty("type").GetString() == "bye")
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", context.RequestAborted);
                    return;
                }
            }
        });

        app.MapGet("/.well-known/fleetlink.json", (HttpContext context) =>
        {
            string host = context.Request.Host.ToString();
            return Results.Json(new
            {
                fleetlink = 1,
                service = new { name = "Fixture", api = "http://" + host },
                pairing = new { url = $"http://{host}/pair", unpairUrl = $"http://{host}/unpair",
                    instructions = "Use a fixture code", code = new { length = 6, alphabet = "ABC234" } },
                fleetDiscovery = new { url = $"http://{host}/fleets", protocol = 1, auth = "bearer", pollIntervalMs = 15000,
                    membership = true, telemetryBaseUrl = $"ws://{host}/fleet/" },
                telemetry = new
                {
                    url = $"ws://{host}/stream", protocol = 2, auth = "bearer", compression = Array.Empty<string>(),
                    streams = new { frames = new { send = true, strip = new[] { "actor.state.seat_name" } }, log = new { send = true, filterVersion = 3 } },
                    timing = new { sendIntervalMs = 80, sameIntervalMs = 160, spawnGraceMs = 1600, reconnectMaxMs = 60 },
                    limits = new { maxMessageBytes = 65536, maxMessagesPerSecond = 40 }
                }
            });
        });

        await app.StartAsync(deadline.Token);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                                .Single(value => new Uri(value).Host == "127.0.0.1");
            var grpcAddress = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                .Single(value => new Uri(value).Host == "[::1]");
            CheckForwardingLog();
            await CheckStreamReconnect(grpcAddress, deadline.Token);
            await CheckPassphrase(grpcAddress, deadline.Token);
            using var client = new PairingClient();
            var service = await client.DiscoverAsync(address, deadline.Token);
            var member = new PairedMember(service, "Tester", "test-token");
            var forwarder = new TelemetryForwarder(client);
            using var share = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var arrivals = Channel.CreateUnbounded<DateTimeOffset>();
            var run = forwarder.RunAsync(member, LocalTelemetry.ReadAsync(share.Token, grpcAddress), new StatusQueue(states), () => "paused", share.Token,
                "alpha", () => arrivals.Reader.TryRead(out var arrival) ? arrival : null);

            async Task WaitForState(ForwardingState expected)
            {
                while (await states.Reader.ReadAsync(deadline.Token) != expected) { }
            }
            async Task<JsonElement> Message(string type)
            {
                var item = await received.Reader.ReadAsync(deadline.Token);
                Ensure(item.GetProperty("type").GetString() == type, $"Expected {type}, received {item}");
                return item;
            }

            await WaitForState(ForwardingState.WaitingForTelemetry);
            Ensure(Volatile.Read(ref attempts) == 0, "Connected before a local frame");
            var frame = new TelemetryStreamResponse
            {
                Actor = new ActorFrame
                {
                    Vitals = new ActorVitals { Health = new Gauge { Current = 90, Max = 100 } },
                    State = new ActorState { UecBalance = 12345, SeatName = "discard me" }
                },
                Vehicle = new VehicleFrame { State = new VehicleState { Type = VehicleType.Spaceship } }
            };
            await outgoing.Writer.WriteAsync(frame, deadline.Token);
            await WaitForState(ForwardingState.AnotherSource);
            await Message("hello");
            var first = (await Message("frame")).GetProperty("frame");
            Ensure(first.GetProperty("actor").GetProperty("vitals").GetProperty("health").GetProperty("current").GetInt32() == 90,
                "Health did not arrive");
            Ensure(!first.GetProperty("actor").TryGetProperty("state", out var actorState) || !actorState.EnumerateObject().Any(),
                "Filtered telemetry left the client");
            Ensure(first.GetProperty("vehicle").GetProperty("state").GetProperty("type").GetString() == "VEHICLE_TYPE_SPACESHIP",
                "Vehicle enum did not use its proto name");

            var arrivalTime = DateTimeOffset.UtcNow;
            await arrivals.Writer.WriteAsync(arrivalTime, deadline.Token);
            var arrivalMessage = await Message("log");
            var line = arrivalMessage.GetProperty("lines").EnumerateArray().Single().GetString();
            Ensure(line == $"<{arrivalTime.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}> [Notice] <Quantum Drive Arrived>",
                "The fleet must receive only the canonical arrival event.");
            await outgoing.Writer.WriteAsync(frame, deadline.Token);
            await Message("same");
            var injured = frame.Clone();
            injured.Actor.Vitals.Health.Current = 55;
            injured.Events = new EventsFrame { Events = { new GameEvent { Type = GameEvent.Types.GameEventType.ActorDowned } } };
            await outgoing.Writer.WriteAsync(injured, deadline.Token);
            var update = (await Message("frame")).GetProperty("frame");
            Ensure(update.GetProperty("actor").GetProperty("vitals").GetProperty("health").GetProperty("current").GetInt32() == 55 &&
                update.GetProperty("events").GetProperty("events").GetArrayLength() == 1, "Health update or one-shot event missing");

            share.Cancel();
            Ensure((await Message("bye")).GetProperty("reason").GetString() == "paused", "Pause did not send bye");
            await run.WaitAsync(deadline.Token);
            // Wait until the server-side reader can no longer consume the next session's frame.
            await localStreamsEnded.Reader.ReadAsync(deadline.Token);

            // The resumed session follows a Game.log: a ship channel joined ten minutes ago (older than the
            // live window) and a shard joined a moment ago.
            var logFolder = Directory.CreateTempSubdirectory("fleetlink-log-");
            string Stamp(TimeSpan ago) => (DateTimeOffset.UtcNow - ago).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            await File.WriteAllTextAsync(Path.Combine(logFolder.FullName, "Game.log"),
                $"<{Stamp(TimeSpan.FromMinutes(10))}> [Notice] <SHUDEvent_OnNotification> Added notification \"You have joined channel 'RSI Perseus : TeeJays'\" [3] to queue. New queue size: 1\n" +
                $"<{Stamp(TimeSpan.FromMinutes(9))}> [Notice] <Not forwarded> secret\n" +
                $"<{Stamp(TimeSpan.FromSeconds(1))}> [Notice] <Join PU> address[192.0.2.4] port[64300] shard[pub_euw1b_1_2] locationId[1] [Team_GameServices]\n",
                deadline.Token);
            using var resumed = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var resume = forwarder.RunAsync(member, LocalTelemetry.ReadAsync(resumed.Token, grpcAddress), new StatusQueue(states), () => "quit", resumed.Token,
                gameLogFolder: logFolder.FullName, followGameLog: true);
            await WaitForState(ForwardingState.WaitingForTelemetry);
            await Task.Delay(750, deadline.Token); // the follower reads the file every 250 ms
            await outgoing.Writer.WriteAsync(frame, deadline.Token);
            await Message("hello");
            var catchUp = await Message("log");
            Ensure(catchUp.GetProperty("catchUp").GetBoolean() && catchUp.GetProperty("ageMs").GetInt64() >= 590_000 &&
                catchUp.GetProperty("lines").EnumerateArray().Select(line => line.GetString()).SequenceEqual(
                    [$"{catchUp.GetProperty("lines")[0].GetString()![..26]} [Notice] <SHUDEvent_OnNotification> Added notification \"You have joined channel 'RSI Perseus : TeeJays'\""]),
                $"A new connection must start with the older log lines as catch-up: {catchUp}");
            await Message("frame");
            var live = await Message("log");
            Ensure(!live.TryGetProperty("catchUp", out _) &&
                live.GetProperty("lines").EnumerateArray().Single().GetString()!.EndsWith("<Join PU> shard[pub_euw1b_1_2]", StringComparison.Ordinal),
                $"A recent unsent line must go live, filtered: {live}");
            while (true)
            {
                var message = await received.Reader.ReadAsync(deadline.Token);
                if (message.GetProperty("type").GetString() != "bye") continue;
                Ensure(message.GetProperty("reason").GetString() == "not_spawned", "Idle session did not close");
                break;
            }
            await WaitForState(ForwardingState.WaitingForTelemetry);
            await outgoing.Writer.WriteAsync(frame, deadline.Token);
            await Message("hello");
            var replay = await Message("log");
            Ensure(replay.GetProperty("catchUp").GetBoolean() && replay.GetProperty("lines").GetArrayLength() == 2 &&
                replay.GetProperty("ageMs").GetInt64() < 60_000,
                $"A reconnect must replay the session's log as catch-up, so the service can rebuild its state: {replay}");
            await Message("frame");
            closeAsRevoked.TrySetResult();
            await WaitForState(ForwardingState.Revoked);
            await resume.WaitAsync(deadline.Token);
            logFolder.Delete(true);
            Console.WriteLine("Loopback gRPC and WebSocket checks passed (health, privacy filter, keepalive, contention, pause, idle reconnect, log catch-up and revocation).");
        }
        finally
        {
            outgoing.Writer.TryComplete();
            await deadline.CancelAsync();
            await app.StopAsync();
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class StatusQueue(Channel<ForwardingState> states) : IProgress<ForwardingState>
    {
        public void Report(ForwardingState value) => states.Writer.TryWrite(value);
    }
}

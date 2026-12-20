using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FleetLink.Contracts;

namespace FleetLink.Core;

internal sealed record FleetDiscoverySettings(Uri Url, int PollIntervalMs, bool Membership, Uri? TelemetryBase, bool ConcurrentOrgSharing);

public sealed partial class PairingClient
{
    private static FleetDiscoverySettings? ReadFleetDiscovery(JsonElement manifest, Uri api)
    {
        if (!manifest.TryGetProperty("fleetDiscovery", out var discovery) || discovery.ValueKind != JsonValueKind.Object ||
            !discovery.TryGetProperty("protocol", out var protocol) || protocol.ValueKind != JsonValueKind.Number ||
            !protocol.TryGetInt32(out var version) || version != 1 ||
            !discovery.TryGetProperty("auth", out var auth) || auth.ValueKind != JsonValueKind.String || auth.GetString() != "bearer" ||
            !discovery.TryGetProperty("url", out var value) || value.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(value.GetString(), UriKind.Absolute, out var url) || !SameOrigin(api, url) ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
            !discovery.TryGetProperty("pollIntervalMs", out var interval) || interval.ValueKind != JsonValueKind.Number ||
            !interval.TryGetInt32(out var ms) || ms <= 0)
            return null;
        Uri? telemetryBase = null;
        if (discovery.TryGetProperty("telemetryBaseUrl", out var endpoint) && endpoint.ValueKind == JsonValueKind.String &&
            Uri.TryCreate(endpoint.GetString(), UriKind.Absolute, out var candidate) &&
            candidate.Scheme == (api.Scheme == "https" ? "wss" : "ws") &&
            candidate.UserInfo.Length == 0 && candidate.Query.Length == 0 && candidate.Fragment.Length == 0 &&
            candidate.AbsolutePath.EndsWith('/') &&
            SameOrigin(api, new UriBuilder(candidate) { Scheme = api.Scheme, Port = candidate.Port }.Uri))
        {
            telemetryBase = candidate;
        }
        return new FleetDiscoverySettings(url, Math.Clamp(ms, 5000, 300000),
            discovery.TryGetProperty("membership", out var membership) && membership.ValueKind == JsonValueKind.True, telemetryBase,
            discovery.TryGetProperty("concurrentOrgSharing", out var concurrent) && concurrent.ValueKind == JsonValueKind.True);
    }

    public async IAsyncEnumerable<FleetDiscoveryUpdate> WatchFleetsAsync(PairedMember member,
        [EnumeratorCancellation] CancellationToken token)
    {
        FleetDiscoverySettings? settings = null;
        int failureDelay = 5000;
        long refreshManifestAt = 0;
        while (!token.IsCancellationRequested)
        {
            FleetDiscoveryUpdate update;
            try
            {
                if (settings is null || Environment.TickCount64 >= refreshManifestAt)
                {
                    var fresh = await DiscoverAsync(member.Service.Server.AbsoluteUri, token).ConfigureAwait(false);
                    settings = SameOrigin(member.Service.Api, fresh.Api) ? fresh.FleetDiscovery : null;
                    refreshManifestAt = Environment.TickCount64 + 30_000;
                }

                update = settings is null
                    ? Empty(FleetDiscoveryState.Unsupported)
                    : await ReadFleetsAsync(settings, member.Token, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or IOException or JsonException or InvalidOperationException or KeyNotFoundException or TaskCanceledException)
            {
                update = Empty(FleetDiscoveryState.Unavailable);
                settings = null;
            }

            yield return update;
            if (update.State is FleetDiscoveryState.Unsupported or FleetDiscoveryState.AccessDenied or FleetDiscoveryState.PairingRevoked)
                yield break;

            int delay = settings?.PollIntervalMs ?? failureDelay;
            failureDelay = settings is null ? Math.Min(failureDelay * 2, 120000) : 5000;
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }

    private async Task<FleetDiscoveryUpdate> ReadFleetsAsync(FleetDiscoverySettings settings, string credential, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.Url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return Empty(FleetDiscoveryState.Unsupported);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return Empty(FleetDiscoveryState.PairingRevoked);
        if (response.StatusCode == HttpStatusCode.Forbidden) return Empty(FleetDiscoveryState.AccessDenied);
        response.EnsureSuccessStatusCode();

        var document = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        var fleets = document.GetProperty("fleets").EnumerateArray()
            .Select(entry => new DiscoverableFleet(Required(entry, "id"), Required(entry, "name"))
            {
                FleetTelemetryAvailable = settings.TelemetryBase is not null,
                ConfirmedSignup = entry.TryGetProperty("confirmedSignup", out var confirmed) && confirmed.ValueKind == JsonValueKind.True,
                ConcurrentOrgSharing = settings.ConcurrentOrgSharing,
                Order = entry.TryGetProperty("order", out var order) ? ReadOrder(order) : null,
                Orders = ReadOrders(entry),
                IsVip = entry.TryGetProperty("vip", out var vip) && vip.ValueKind == JsonValueKind.True,
                SquadName = OptionalText(entry, "membership") == "joined" && entry.TryGetProperty("squad", out var squad)
                    ? OptionalText(squad, "name") : null,
                SharingRequirementNotice = ReadSharingRequirementNotice(entry),
                Telemetry = ReadFleetTelemetry(entry),
                Membership = settings.Membership && entry.TryGetProperty("membership", out var state) &&
                    state.ValueKind == JsonValueKind.String ? state.GetString() : null,
            }).ToArray();
        return new FleetDiscoveryUpdate(FleetDiscoveryState.Available, fleets);
    }

    public async Task<string> ChangeFleetMembershipAsync(PairedMember member, string fleetId, bool leave, CancellationToken token,
        bool requireConfirmedSignup = false)
    {
        var fresh = await DiscoverAsync(member.Service.Server.AbsoluteUri, token).ConfigureAwait(false);
        if (!SameOrigin(member.Service.Api, fresh.Api) || fresh.FleetDiscovery is not { Membership: true } settings)
            throw new InvalidOperationException("Fleet membership is unavailable on this server.");
        var url = new UriBuilder(settings.Url)
        {
            Path = settings.Url.AbsolutePath.TrimEnd('/') + "/" + Uri.EscapeDataString(fleetId) + "/membership",
            Query = requireConfirmedSignup ? "confirmedSignup=1" : settings.Url.Query.TrimStart('?'),
        }.Uri;
        using var request = new HttpRequestMessage(leave ? HttpMethod.Delete : HttpMethod.Put, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", member.Token);
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict && !requireConfirmedSignup) return "ended";
        response.EnsureSuccessStatusCode();
        var document = await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
        return Required(document, "state");
    }

    private static IReadOnlyList<FleetMemberTelemetry> ReadFleetTelemetry(JsonElement fleet)
    {
        if (!fleet.TryGetProperty("membership", out var membership) || membership.ValueKind != JsonValueKind.String ||
            membership.GetString() != "joined" || !fleet.TryGetProperty("telemetry", out var telemetry) ||
            telemetry.ValueKind != JsonValueKind.Array) return Array.Empty<FleetMemberTelemetry>();

        var members = new List<FleetMemberTelemetry>();
        foreach (var member in telemetry.EnumerateArray())
        {
            if (OptionalText(member, "name") is not { Length: > 0 } name) continue;
            members.Add(new FleetMemberTelemetry(name, OptionalText(member, "ship"),
                OptionalNumber(member, "speed"), OptionalNumber(member, "heading"), OptionalNumber(member, "health"))
            {
                Status = OptionalText(member, "status"),
                Role = OptionalText(member, "role"),
                Hull = OptionalNumber(member, "hull"),
                Shields = OptionalNumber(member, "shields"),
                IsVip = member.TryGetProperty("vip", out var vip) && vip.ValueKind == JsonValueKind.True,
            });
        }
        return members;
    }

    private static string? OptionalText(JsonElement entry, string field) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(field, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static double? OptionalNumber(JsonElement entry, string field) =>
        entry.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.Number &&
        property.TryGetDouble(out double value) && double.IsFinite(value) ? value : null;

    private static string? ReadSharingRequirementNotice(JsonElement fleet)
    {
        if (OptionalText(fleet, "membership") != "joined" ||
            !fleet.TryGetProperty("missingSharing", out var missing) ||
            missing.ValueKind != JsonValueKind.Array) return null;
        var labels = missing.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
            ? value.GetString() switch
            {
                "location" => "location and heading",
                "ship" => "ship and flight readings",
                "vitals" => "player vitals",
                "gameLog" => "Game.log events",
                _ => null
            }
            : null).OfType<string>().Distinct().ToArray();
        return labels.Length == 0 ? null : $"Fleet sharing paused. Review permissions on the fleet page. Required: {string.Join(", ", labels)}.";
    }

    private static IReadOnlyList<FleetOrder> ReadOrders(JsonElement fleet)
    {
        if (fleet.TryGetProperty("orders", out var orders) && orders.ValueKind == JsonValueKind.Array)
            return orders.EnumerateArray().Select(ReadOrder).OfType<FleetOrder>().ToArray();
        return fleet.TryGetProperty("order", out var order) && ReadOrder(order) is { } legacy ? [legacy] : [];
    }

    private static FleetOrder? ReadOrder(JsonElement order)
    {
        if (order.ValueKind != JsonValueKind.Object ||
            !order.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !order.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String ||
            !order.TryGetProperty("issuedAt", out var issued) || issued.ValueKind != JsonValueKind.Number || !issued.TryGetInt64(out long issuedAt)) return null;
        long? ackAt = order.TryGetProperty("acknowledgedAt", out var ack) && ack.ValueKind == JsonValueKind.Number &&
            ack.TryGetInt64(out long value) ? value : null;
        return new FleetOrder(id.GetString()!, text.GetString()!, issuedAt, ackAt)
        {
            Scope = OptionalText(order, "scope") is "fleet" or "squad" ? OptionalText(order, "scope")! : "individual",
            RequiresAcknowledgement = !order.TryGetProperty("requiresAcknowledgement", out var required) ||
                required.ValueKind != JsonValueKind.False
        };
    }

    public async Task AcknowledgeFleetOrderAsync(PairedMember member, string fleetId, string orderId, CancellationToken token)
    {
        var fresh = await DiscoverAsync(member.Service.Server.AbsoluteUri, token).ConfigureAwait(false);
        if (!SameOrigin(member.Service.Api, fresh.Api) || fresh.FleetDiscovery is not { Membership: true } settings)
            throw new InvalidOperationException("Fleet orders are unavailable on this server.");
        var url = new UriBuilder(settings.Url)
        {
            Path = settings.Url.AbsolutePath.TrimEnd('/') + "/" + Uri.EscapeDataString(fleetId) + "/order",
        }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = JsonContent.Create(new { id = orderId }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", member.Token);
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static FleetDiscoveryUpdate Empty(FleetDiscoveryState state) => new(state, Array.Empty<DiscoverableFleet>());
}

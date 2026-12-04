using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FleetLink.Contracts;

namespace FleetLink.Core;

internal sealed record FleetDiscoverySettings(Uri Url, int PollIntervalMs);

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
        return new FleetDiscoverySettings(url, Math.Clamp(ms, 5000, 300000));
    }

    public async IAsyncEnumerable<FleetDiscoveryUpdate> WatchFleetsAsync(PairedMember member,
        [EnumeratorCancellation] CancellationToken token)
    {
        FleetDiscoverySettings? settings = null;
        int failureDelay = 5000;
        while (!token.IsCancellationRequested)
        {
            FleetDiscoveryUpdate update;
            try
            {
                if (settings is null)
                {
                    var fresh = await DiscoverAsync(member.Service.Server.AbsoluteUri, token).ConfigureAwait(false);
                    if (SameOrigin(member.Service.Api, fresh.Api)) settings = fresh.FleetDiscovery;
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
            .Select(entry => new DiscoverableFleet(Required(entry, "id"), Required(entry, "name"))).ToArray();
        return new FleetDiscoveryUpdate(FleetDiscoveryState.Available, fleets);
    }

    private static FleetDiscoveryUpdate Empty(FleetDiscoveryState state) => new(state, Array.Empty<DiscoverableFleet>());
}

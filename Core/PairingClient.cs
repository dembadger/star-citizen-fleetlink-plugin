using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace FleetLink.Core;

public sealed record Service(Uri Server, string Name, Uri Api, Uri Pair, Uri Unpair,
    string Instructions, int CodeLength, string Alphabet)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public TelemetrySettings? Telemetry { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal FleetDiscoverySettings? FleetDiscovery { get; init; }
}
public sealed record PairedMember(Service Service, string UserName, string Token)
{
    public override string ToString() => UserName;
}

public sealed partial class PairingClient : IDisposable
{
    private readonly HttpClient http;
    public PairingClient(HttpMessageHandler? handler = null)
    {
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 128 * 1024
        };
    }

    private static Uri Endpoint(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback))
            throw new InvalidDataException("Enter a valid HTTPS address. Localhost also supports HTTP.");
        return uri;
    }

    private static string Required(JsonElement element, string field)
    {
        if (!element.TryGetProperty(field, out var property) || property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
            throw new InvalidDataException($"The service returned an incomplete response ({field}).");
        return property.GetString()!;
    }

    public async Task<Service> DiscoverAsync(string address, CancellationToken cancellationToken = default)
    {
        address = address.Trim();
        var server = Endpoint(address.Contains("://") ? address : "https://" + address);
        var url = new Uri(server, "/.well-known/fleetlink.json");
        for (int redirects = 0; redirects <= 5; redirects++)
        {
            using var response = await http.GetAsync(url, cancellationToken);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is Uri location)
            {
                url = Endpoint(new Uri(url, location).AbsoluteUri);
                if (!server.IsLoopback && url.IsLoopback) throw new InvalidDataException("Invalid discovery redirect.");
                continue;
            }
            response.EnsureSuccessStatusCode();
            var manifest = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (manifest.GetProperty("fleetlink").GetInt32() != 1)
                throw new InvalidDataException("Update FleetLink to support this server’s manifest version.");
            var service = manifest.GetProperty("service");
            var pairing = manifest.GetProperty("pairing");
            var code = pairing.GetProperty("code");
            var api = Endpoint(Required(service, "api"));
            var pair = Endpoint(Required(pairing, "url"));
            var unpair = Endpoint(Required(pairing, "unpairUrl"));
            if ((!server.IsLoopback && api.IsLoopback) || !SameOrigin(api, pair) || !SameOrigin(api, unpair))
                throw new InvalidDataException("The pairing endpoints must belong to the displayed API host.");
            return new Service(server, Required(service, "name"), api, pair, unpair,
                Required(pairing, "instructions"), code.GetProperty("length").GetInt32(), Required(code, "alphabet")) {
                    Telemetry = ReadTelemetry(manifest, api),
                    FleetDiscovery = ReadFleetDiscovery(manifest, api)
                };
        }
        throw new InvalidDataException("Too many server redirects.");
    }

    public static bool SameOrigin(Uri a, Uri b) =>
        a.GetLeftPart(UriPartial.Authority).Equals(b.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    public async Task<PairedMember> PairAsync(Service service, string input, string label)
    {
        var code = new string(input.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        if (code.Length != service.CodeLength || !code.All(service.Alphabet.Contains))
            throw new ArgumentException($"Enter the {service.CodeLength}-character code from the website.");
        using var response = await http.PostAsJsonAsync(service.Pair, new { code, label = label[..Math.Min(64, label.Length)] });
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidDataException("Code unknown or expired. Generate a new code on the website.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new InvalidDataException("Too many attempts. Wait a minute before trying again.");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return new PairedMember(service, Required(body, "userName"), Required(body, "token"));
    }

    internal async Task<bool> IsUnpairEndpointReachableAsync(Service service, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var request = new HttpRequestMessage(HttpMethod.Head, service.Unpair);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            // A POST-only endpoint may reply 404 or 405 to the unauthenticated HEAD.
            return (int)response.StatusCode < 500;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    public async Task<bool> UnpairAsync(PairedMember member)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, member.Service.Unpair);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", member.Token);
        using var response = await http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public void Dispose() => http.Dispose();
}

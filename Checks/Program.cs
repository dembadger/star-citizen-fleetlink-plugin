using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FleetLink.Core;
using FleetLink.Contracts;
using FleetLink.Desktop;
using FleetLink.PluginHost;

static void Check(bool ok, string detail)
{
    if (!ok) throw new Exception(detail);
}

var profileDirectory = Directory.CreateTempSubdirectory("fleetlink-pairing-");
try
{
    var profileFile = Path.Combine(profileDirectory.FullName, "fleetlink-org.json");
    File.WriteAllText(profileFile, """{"websiteUrl":"https://org.example/","serverUrl":"http://localhost:8799/"}""");
    var profile = PairingProfile.Read(profileDirectory.FullName);
    Check(profile.Website?.Host == "org.example" && profile.Server?.Port == 8799, "Read both optional pairing URLs");
    File.WriteAllText(profileFile, """{"websiteUrl":"file:///C:/foo","serverUrl":"https://org.example/api"}""");
    profile = PairingProfile.Read(profileDirectory.FullName);
    Check(profile.Website is null && profile.Server?.AbsolutePath == "/api", "Ignore an unsafe URL independently");
    File.WriteAllText(profileFile, "{");
    profile = PairingProfile.Read(profileDirectory.FullName);
    Check(profile.Website is null && profile.Server is null, "Malformed pairing defaults are optional");
}
finally { profileDirectory.Delete(recursive: true); }

if (Environment.GetEnvironmentVariable("KFSC_LOG_FILTER_VECTORS") is { Length: > 0 } vectorsPath)
{
    using var vectors = JsonDocument.Parse(File.ReadAllText(vectorsPath));
    int count = 0;
    foreach (var entry in vectors.RootElement.GetProperty("cases").EnumerateArray())
    {
        var expected = entry.GetProperty("out").GetString();
        var actual = LogFilter.Filter(entry.GetProperty("in").GetString()!);
        Check(expected == actual, $"KFSC log filter mismatch in vector {count}");
        if (actual is not null) Check(LogFilter.Filter(actual) == actual, $"Unsafe canonical log vector {count}");
        count++;
    }
    Console.WriteLine($"KFSC Game.log parity verified against {count} canonical filter vectors.");
}

var wallet = new WalletSession();
Check(wallet.Update(false, 1000, 0, 1) is null, "Wallet must start off");
Check(wallet.Update(true, 0, 0, 1) is null, "Missing proto balance must be ignored");
Check(wallet.Update(true, 1000, 100, 1) is { Balance: 1000, Earned: 0, Spent: 0 }, "Initial wallet report");
Check(wallet.Update(true, 1300, 200, 1) is { Balance: 1300, Earned: 300, Spent: 0 }, "Wallet earnings");
var spend = wallet.Update(true, 1200, 300, 1);
Check(spend is { Balance: 1200, Earned: 300, Spent: 100 }, "Wallet spending");
var reconnect = JsonSerializer.SerializeToElement(wallet.WithCurrentAge(spend!, 600));
Check(reconnect.GetProperty("sinceAgoMs").GetInt64() == 500 &&
    reconnect.GetProperty("series").GetArrayLength() == 3, "Reconnect wallet age and series");
Check(wallet.Update(false, 1200, 700, 1) is null, "Wallet opt-out must clear the report");
Check(wallet.Update(true, 1400, 800, 1) is { Balance: 1400, Earned: 0, Spent: 0 }, "Wallet opt-in resets totals");
Check(wallet.Update(true, 1600, 900, 2) is { Balance: 1600, Earned: 0, Spent: 0 }, "Universe change resets totals");

var calls = new List<string>();
var unpairStatus = HttpStatusCode.NoContent;
var version = 1;
string? discoveryUrl = null;
var discoveryStatus = HttpStatusCode.OK;
using var client = new PairingClient(new Handler(async request =>
{
    var path = request.RequestUri!.AbsolutePath;
    calls.Add(path);
    if (path == "/.well-known/fleetlink.json")
    {
        Check(request.Headers.Authorization == null, "Discovery carried credentials");
        if (request.RequestUri.Host == "fleet.example")
            return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://api.example/manifest") } };
    }
    if (path == "/manifest")
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new {
            fleetlink = version,
            fleetDiscovery = discoveryUrl is null ? null : new { protocol = 1, auth = "bearer", url = discoveryUrl, pollIntervalMs = 15000, membership = true },
            service = new { name = "Test fleet", api = "https://api.example" },
            pairing = new { url = "https://api.example/pair", unpairUrl = "https://api.example/unpair",
                instructions = "Generate your code", code = new { length = 6, alphabet = "ABC234" } }
        }) };
    if (path == "/fleets")
    {
        Check(request.Method == HttpMethod.Get && request.RequestUri.Host == "api.example" &&
            request.Headers.Authorization?.ToString() == "Bearer synthetic-test-credential", "Incorrect fleet discovery request");
        return new HttpResponseMessage(discoveryStatus)
        {
            Content = JsonContent.Create(new { fleets = new[] { new { id = "example", name = "Test operation", membership = "joined",
                missingSharing = new[] { "vitals" },
                telemetry = new[] { new { name = "Pilot", ship = "ORIG_m80", speed = 45, heading = 92 } },
                order = new { id = "order-1", text = "Hold position", issuedAt = 1L, acknowledgedAt = (long?)null } } } })
        };
    }
    if (path == "/fleets/example/order")
    {
        Check(request.Method == HttpMethod.Patch && request.Headers.Authorization?.ToString() ==
            "Bearer synthetic-test-credential", "Incorrect order acknowledgement request");
        var json = await request.Content!.ReadFromJsonAsync<JsonElement>();
        Check(json.GetProperty("id").GetString() == "order-1", "Incorrect acknowledgement ID");
        return new HttpResponseMessage(HttpStatusCode.OK);
    }
    if (path == "/pair")
    {
        var json = await request.Content!.ReadFromJsonAsync<JsonElement>();
        Check(request.Method == HttpMethod.Post, "Wrong pairing verb");
        Check(json.GetProperty("label").GetString()!.Length == 64, "Label limit");
        return json.GetProperty("code").GetString() switch {
            "ABC234" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { userName = "Tester", token = "synthetic-test-credential" }) },
            "AAA222" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }
    if (path == "/unpair" && request.Method == HttpMethod.Head)
    {
        Check(request.Headers.Authorization is null, "Reachability probe sent a credential");
        return new HttpResponseMessage(unpairStatus);
    }
    Check(path == "/unpair" && request.Method == HttpMethod.Post &&
        request.Headers.Authorization?.ToString() == "Bearer synthetic-test-credential", "Incorrect unpair request");
    return new HttpResponseMessage(unpairStatus);
}));

var service = await client.DiscoverAsync("fleet.example");
Check(service.Api.Host == "api.example" && service.Name == "Test fleet", "Redirected discovery");
var label = new string('F', 70);
var member = await client.PairAsync(service, "abc-234", label);
Check(member.UserName == "Tester", "Pairing response");

async Task<FleetDiscoveryUpdate> FirstFleetUpdateAsync()
{
    await using var updates = client.WatchFleetsAsync(member, CancellationToken.None).GetAsyncEnumerator();
    Check(await updates.MoveNextAsync(), "Missing initial fleet snapshot");
    return updates.Current;
}

Check((await FirstFleetUpdateAsync()).State == FleetDiscoveryState.Unsupported, "Undeclared fleet discovery");
discoveryUrl = "https://other.example/fleets";
Check((await FirstFleetUpdateAsync()).State == FleetDiscoveryState.Unsupported && !calls.Contains("/fleets"),
    "Cross-origin fleet endpoint must never receive a credential");
discoveryUrl = "https://api.example/fleets";
var roster = await FirstFleetUpdateAsync();
Check(roster.State == FleetDiscoveryState.Available && roster.Fleets.Single().Name == "Test operation",
    "Existing pairing must discover an available fleet");
var joinedFleet = (await FirstFleetUpdateAsync()).Fleets.Single();
Check(joinedFleet.SharingRequirementNotice?.Contains("player vitals") == true, "Missing requirements were not surfaced");
Check(joinedFleet.Order?.Text == "Hold position", "Fleet order was not delivered");
Check(joinedFleet.Telemetry.Single() == new FleetMemberTelemetry("Pilot", "ORIG_m80", 45, 92), "Fleet readings were not delivered");
await client.AcknowledgeFleetOrderAsync(member, "example", "order-1", CancellationToken.None);
Check(calls.Contains("/fleets/example/order"), "Acknowledgement did not reach the fleet endpoint");
discoveryStatus = HttpStatusCode.Unauthorized;
var revoked = await FirstFleetUpdateAsync();
Check(revoked.State == FleetDiscoveryState.PairingRevoked && revoked.Fleets.Count == 0,
    "Revocation must clear the roster");
discoveryUrl = null;

if (OperatingSystem.IsWindows())
{
    var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    var path = Path.Combine(dir, "pair.dat");
    try
    {
        var store = new PairingStore(path);
        Check(store.Load() == null, "New installation");
        store.Save(member);
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(member.Token), "Plaintext credential");
        var restored = new PairingStore(path).Load()!;
        Check(restored == member, "Restart did not restore pairing");
        unpairStatus = HttpStatusCode.ServiceUnavailable;
        Check(!await client.IsUnpairEndpointReachableAsync(restored.Service, CancellationToken.None), "Outage was treated as reachable");
        try { await client.UnpairAsync(restored); throw new Exception("Accepted offline unpair"); }
        catch (HttpRequestException) { Check(store.Load() == member, "Lost pairing during outage"); }
        unpairStatus = HttpStatusCode.MethodNotAllowed;
        Check(await client.IsUnpairEndpointReachableAsync(restored.Service, CancellationToken.None), "POST-only endpoint was treated as offline");
        unpairStatus = HttpStatusCode.Unauthorized;
        Check(!await client.UnpairAsync(restored), "Revoked credential");
        unpairStatus = HttpStatusCode.NoContent;
        Check(await client.UnpairAsync(restored), "Successful unpair");
        using (var localPlugin = new FleetLinkPlugin(path))
        {
            Check(localPlugin.LoadPairing() is not null, "Expected saved pairing before forgetting");
            localPlugin.ForgetPairing();
            Check(localPlugin.LoadPairing() is null, "Forgotten pairing reloaded");
        }
        Check(store.Load() == null, "Credential retained");
    }
    finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

}

await ForwardingCheck.RunAsync();

var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    File.WriteAllText(Path.Combine(root, "selected-version"), "0.3.1");
    using var runtime = new PluginRuntime(root, AppContext.BaseDirectory, new Version(0, 3, 0));
    using var loaded = runtime.Open(Path.Combine(root, "pair.dat"));
    Check(runtime.UsingBundledFallback && runtime.ActiveVersion == new Version(0, 3, 0), "Bundled plugin fallback failed");
    Check(loaded.LoadPairing() is null, "A new installation should be unpaired");
    GC.Collect();
    GC.WaitForPendingFinalizers();
    var pluginAssembly = loaded.GetType().Assembly;
    var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(pluginAssembly)!;
    Check(ReferenceEquals(context.LoadFromAssemblyName(pluginAssembly.GetName()), pluginAssembly),
        "The open plugin should still resolve assemblies after garbage collection");
}
finally { Directory.Delete(root, true); }

foreach (var (code, message) in new[] { ("AAA222", "Too many attempts"), ("BBB333", "expired") })
{
    try { await client.PairAsync(service, code, label); throw new Exception("Accepted invalid code"); }
    catch (InvalidDataException error) when (error.Message.Contains(message)) { }
}
version = 2;
try { await client.DiscoverAsync("fleet.example"); throw new Exception("Accepted unknown version"); }
catch (InvalidDataException error) when (error.Message.Contains("Update FleetLink")) { }
Console.WriteLine("Pairing, forwarding and fleet discovery checks passed.");

sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request);
}

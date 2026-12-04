using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FleetLink.Core;
using FleetLink.PluginHost;

static void Check(bool ok, string detail)
{
    if (!ok) throw new Exception(detail);
}

var calls = new List<string>();
var unpairStatus = HttpStatusCode.NoContent;
var version = 1;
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
            fleetlink = version, service = new { name = "Test fleet", api = "https://api.example" },
            pairing = new { url = "https://api.example/pair", unpairUrl = "https://api.example/unpair",
                instructions = "Generate your code", code = new { length = 6, alphabet = "ABC234" } }
        }) };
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
    Check(path == "/unpair" && request.Method == HttpMethod.Post &&
        request.Headers.Authorization?.ToString() == "Bearer synthetic-test-credential", "Incorrect unpair request");
    return new HttpResponseMessage(unpairStatus);
}));

var service = await client.DiscoverAsync("fleet.example");
Check(service.Api.Host == "api.example" && service.Name == "Test fleet", "Redirected discovery");
var label = new string('F', 70);
var member = await client.PairAsync(service, "abc-234", label);
Check(member.UserName == "Tester", "Pairing response");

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
        try { await client.UnpairAsync(restored); throw new Exception("Accepted offline unpair"); }
        catch (HttpRequestException) { Check(store.Load() == member, "Lost pairing during outage"); }
        unpairStatus = HttpStatusCode.Unauthorized;
        Check(!await client.UnpairAsync(restored), "Revoked credential");
        unpairStatus = HttpStatusCode.NoContent;
        Check(await client.UnpairAsync(restored), "Successful unpair");
        store.Clear();
        Check(store.Load() == null, "Credential retained");
    }
    finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

}

await ForwardingCheck.RunAsync();

var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    File.WriteAllText(Path.Combine(root, "selected-version"), "0.2.1");
    using var runtime = new PluginRuntime(root, AppContext.BaseDirectory, new Version(0, 2, 0));
    using var loaded = runtime.Open(Path.Combine(root, "pair.dat"));
    Check(runtime.UsingBundledFallback && runtime.ActiveVersion == new Version(0, 2, 0), "Bundled plugin fallback failed");
    Check(loaded.LoadPairing() is null, "A new installation should be unpaired");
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
Console.WriteLine("Pairing and forwarding checks passed.");

sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request);
}

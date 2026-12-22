using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Credentials;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?').Split('&').Select(x => x.Split('=', 2))
    .ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));
static async Task<string> Callback(Uri uri, string query, string? host = null)
{
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, uri.Port);
    var bytes = Encoding.ASCII.GetBytes($"GET {uri.AbsolutePath}?{query} HTTP/1.1\r\nHost: {host ?? uri.Authority}\r\nConnection: close\r\n\r\n");
    await client.GetStream().WriteAsync(bytes);
    using var reader = new StreamReader(client.GetStream());
    return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
}
var checks = 0;
using (var login = new OpenRouterPkceLogin())
using (var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
{
    var auth = Query(login.AuthorizationUri);
    var callback = new Uri(auth["callback_url"]);
    Check(callback.IsLoopback && auth["code_challenge_method"] == "S256" && auth["state"].Length >= 32, "Loopback and PKCE required"); checks++;
    var exchanges = 0;
    using var client = new HttpClient(new Stub(async request =>
    {
        exchanges++;
        Check(request.RequestUri!.AbsoluteUri == "https://openrouter.ai/api/v1/auth/keys", "Exchange endpoint must be fixed");
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        var verifier = json.RootElement.GetProperty("code_verifier").GetString()!;
        Check(verifier.Length >= 43 && !login.AuthorizationUri.Query.Contains(verifier), "Verifier must stay out of the browser URL");
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Check(challenge == auth["code_challenge"] && json.RootElement.GetProperty("code").GetString() == "accepted", "Exchange must bind the original verifier and approved code");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"key\":\"sk-or-test-owned-account-only\"}") };
    }));
    var completed = login.CompleteAsync(client, lifetime.Token);
    foreach (var query in new[] { "state=wrong&code=stolen", "code=missing-state", $"state={auth["state"]}&state={auth["state"]}&code=duplicate", $"state={auth["state"]}&code=one&code=two" })
    {
        Check((await Callback(callback, query)).StartsWith("HTTP/1.1 400"), "Invalid callback must be rejected");
        Check(!completed.IsCompleted && exchanges == 0, "Invalid callback must not consume authorization"); checks++;
    }
    Check((await Callback(callback, $"state={auth["state"]}&code=bad-host", "example.com")).StartsWith("HTTP/1.1 400"), "Host must match the loopback listener"); checks++;
    var page = await Callback(callback, $"state={auth["state"]}&code=accepted");
    Check(page.StartsWith("HTTP/1.1 200") && page.Contains("no-store") && !page.Contains("accepted"), "Callback page must not expose authorization details");
    Check(await completed == "sk-or-test-owned-account-only" && exchanges == 1, "Valid callback must exchange exactly once"); checks++;
}
using (var login = new OpenRouterPkceLogin())
using (var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
using (var client = new HttpClient(new Stub(_ => throw new Exception("Declined authorization must not exchange"))))
{
    var auth = Query(login.AuthorizationUri);
    var completed = login.CompleteAsync(client, lifetime.Token);
    await Callback(new Uri(auth["callback_url"]), $"state={auth["state"]}&error=access_denied");
    try { await completed; throw new Exception("Expected cancellation"); } catch (InvalidOperationException) { checks++; }
}
using (var login = new OpenRouterPkceLogin())
using (var lifetime = new CancellationTokenSource())
using (var client = new HttpClient(new Stub(_ => throw new Exception("Cancelled flow must not exchange"))))
{
    var completed = login.CompleteAsync(client, lifetime.Token);
    lifetime.Cancel();
    try { await completed; throw new Exception("Expected cancellation"); } catch (OperationCanceledException) { checks++; }
}
Console.WriteLine($"OpenRouter OAuth boundary checks passed: {checks}. External requests and charges: 0.");

sealed class Stub(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
}

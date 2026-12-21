using System.Net;
using System.Text;
using System.Text.Json;
using LLATIA.Core.Ai;
using LLATIA.Core.Ai.Providers;

var handler = new Capture();
using var http = new HttpClient(handler);
var adapter = new OpenAiCompatibleAdapter(http);
foreach (var (id, kind, thinking) in new[] {
    ("latia-owned-local", AiProviderKind.LocalOpenAiCompatible, false),
    ("latia-owned-local", AiProviderKind.LocalOpenAiCompatible, true),
    ("external", AiProviderKind.LocalOpenAiCompatible, false),
    ("cloud", AiProviderKind.OpenAiCompatible, false),
}) {
    var input = new AiProviderRequest { Messages = Array.Empty<ChatMessage>() };
    typeof(AiProviderRequest).GetProperty("LocalThinking", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(input, thinking);
    var result = await adapter.CompleteAsync(new AiProviderEndpoint { Id = new AiProviderId(id), Kind = kind, BaseUrl = "http://127.0.0.1:1234/v1", ModelId = "fixture" }, null, input);
    if (!result.Success) throw new Exception("Fixture completion failed");
    using var json = JsonDocument.Parse(handler.Body);
    if (id == "latia-owned-local") {
        if (!json.RootElement.GetProperty("cache_prompt").GetBoolean()) throw new Exception("Local prompt cache disabled");
        if (json.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean() != thinking) throw new Exception("Explicit thinking setting changed");
    } else if (json.RootElement.TryGetProperty("cache_prompt", out _) || json.RootElement.TryGetProperty("chat_template_kwargs", out _)) throw new Exception("Local options leaked into external endpoint");
}
Console.WriteLine("Owned local prompt caching, explicit thinking override and external endpoint isolation: passed");
sealed class Capture : HttpMessageHandler {
    public string Body = "";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        Body = await request.Content!.ReadAsStringAsync(ct);
        return new(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}", Encoding.UTF8,"application/json") };
    }
}

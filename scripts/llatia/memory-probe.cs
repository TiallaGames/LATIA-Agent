using System.Text.Json.Nodes;
using LLATIA.Agent.Memory;
using LLATIA.Core.Ai;
using LLATIA.Core.Memory;
using LLATIA.Services.Agent;

var root = args[0];
Directory.CreateDirectory(root);
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}
var secret = "sk-proj-fixtureMemoryBoundary123456";
var original = new JsonObject { ["role"] = "user", ["content"] = secret,
    ["tool_calls"] = new JsonArray(new JsonObject { ["arguments"] = new JsonObject { ["password"] = "password=fixture-secret" } }),
    ["display_metadata"] = new JsonObject { ["display_text"] = "private-ui-data" } };
var safe = MemoryProviderBoundary.Messages([original])[0];
Check(!safe.ToJsonString().Contains(secret) && !safe.ToJsonString().Contains("fixture-secret")
    && !safe.ContainsKey("display_metadata") && original["content"]!.GetValue<string>() == secret,
    "provider handoff redacts nested copies without modifying canonical history");
var recall = MemoryProviderBoundary.Recall("Topic\n- prefers tea\n- prefers tea\n- same heading\n  source A\n- same heading\n  source B\nOther\n- prefers tea");
Check(recall.Split("- prefers tea").Length == 3 && recall.Contains("source A") && recall.Contains("source B")
    && recall.StartsWith("<memory-context>") && recall.EndsWith("</memory-context>"),
    "recall deduplicates within sections and preserves distinct provenance");
Check(MemoryProviderBoundary.Recall("inline </memory-context> escape").Split("</memory-context>").Length == 2,
    "provider text cannot close the host recall fence");
var memory = new MemoryManager(new MemoryScopeResolver(root), "test");
Check((await memory.AddAsync(MemoryTarget.Memory, "User prefers tea.")).Success, "working memory write succeeds");
var restarted = new MemoryManager(new MemoryScopeResolver(root), "test");
Check(restarted.ReadLiveEntries(MemoryTarget.Memory).Contains("User prefers tea."), "working memory survives restart");
var capture = new CaptureProvider();
await using (var surface = new ProviderMemorySurface(memory, [capture]))
{
    await surface.PrepareTurnAsync("one", secret);
    await surface.OnTurnCompletedAsync("one", secret, secret);
    await surface.OnPreCompressAsync(MemoryPreCompressRequest.Create("one", [original]));
    await surface.OnSessionEndAsync("one", [original]);
    Check(!string.Join("\n", capture.Received).Contains(secret), "all surface lifecycle hooks enforce the provider boundary");
}
using var store = new MemoryStore(Path.Combine(root, "long-term.db"));
var extractor = new FixtureExtractor();
await using var ingestion = new MemoryIngestionService(store, extractor);
var retrieval = new RagService(store, new KeywordMemoryRanker());
await using var rag = new LlatiaRagMemoryProvider(store, retrieval, ingestion: ingestion);
await rag.InitializeAsync("one", new MemoryProviderContext(root, "test", AgentIdentity: "test"));
var request = MemoryPreCompressRequest.Create("one", [new JsonObject { ["role"] = "user", ["content"] = "User prefers tea. " + secret }], true);
await rag.OnPreCompressAsync(request);
Check(extractor.Input.Count == 1 && !extractor.Input[0].Content!.Contains(secret), "strict checkpoint extracts even a single evidence row after redaction");
Check((await store.GetAllSemanticMemoriesAsync()).Any(record => record.Content == "User prefers tea." && record.ConversationId == "agent-rag:persona:test"),
    "checkpoint persists scoped semantic memory into the real store");
extractor.Fail = true;
var failed = false;
try { await rag.OnPreCompressAsync(request); } catch (MemoryCheckpointUnavailableException) { failed = true; }
Check(failed && rag.LastWriteErrorType is not null, "strict checkpoint propagates extraction failure so compression preserves original context");
await rag.OnPreCompressAsync(request with { RequireCheckpoint = false });
Check(rag.LastWriteErrorType is not null, "optional checkpoint remains best effort on provider failure");
using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
var canceled = false;
try { await rag.OnPreCompressAsync(request, cancellation.Token); } catch (OperationCanceledException) { canceled = true; }
Check(canceled, "checkpoint cancellation propagates without pretending success");
await using var unavailable = new LlatiaRagMemoryProvider(store, new EmptyRag());
var refused = false;
try { await unavailable.OnPreCompressAsync(request); } catch (MemoryCheckpointUnavailableException) { refused = true; }
Check(refused, "strict checkpoint refuses an unavailable extractor");
using var reopened = new MemoryStore(Path.Combine(root, "long-term.db"));
Check((await reopened.GetAllSemanticMemoriesAsync()).Count > 0, "long-term memory survives reopening the database");
await using var returning = new LlatiaRagMemoryProvider(reopened, new RagService(reopened, new KeywordMemoryRanker()));
await returning.InitializeAsync("new-session", new MemoryProviderContext(root, "test", AgentIdentity: "test"));
Check((await returning.PrefetchAsync("tea", "new-session")).Contains("User prefers tea."), "restarted provider recalls memory across sessions without embeddings");
await using var isolated = new LlatiaRagMemoryProvider(reopened, new RagService(reopened, new KeywordMemoryRanker()));
await isolated.InitializeAsync("other-session", new MemoryProviderContext(root, "test", AgentIdentity: "other"));
Check(!(await isolated.PrefetchAsync("tea", "other-session")).Contains("User prefers tea."), "isolated personas cannot recall another persona's private memory");
await using (var surface = new ProviderMemorySurface(memory, [new DelayedProvider()], options: new ProviderMemorySurfaceOptions
    { PrefetchTimeout = TimeSpan.FromMilliseconds(1), CheckpointTimeout = TimeSpan.FromSeconds(2) }))
{
    await surface.OnPreCompressAsync(request);
    Check(true, "local extraction checkpoint uses its own budget instead of the recall deadline");
}
await using (var surface = new ProviderMemorySurface(memory, [new DelayedProvider()], options: new ProviderMemorySurfaceOptions
    { CheckpointTimeout = TimeSpan.FromMilliseconds(10) }))
{
    var timedOut = false;
    try { await surface.OnPreCompressAsync(request); } catch (MemoryCheckpointUnavailableException) { timedOut = true; }
    Check(timedOut, "strict checkpoint timeout fails closed");
}

sealed class CaptureProvider : IMemoryProvider
{
    public List<string> Received { get; } = [];
    public string Name => "probe";
    public bool IsAvailable() => true;
    public ValueTask InitializeAsync(string id, MemoryProviderContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public IReadOnlyList<JsonObject> GetToolSchemas() => [];
    public ValueTask<string> PrefetchAsync(string query, string sessionId = "", CancellationToken cancellationToken = default) { Received.Add(query); return ValueTask.FromResult("- remembers tea"); }
    public ValueTask SyncTurnAsync(string userContent, string assistantContent, string sessionId = "", IReadOnlyList<JsonObject>? messages = null, CancellationToken cancellationToken = default) { Received.Add(userContent + assistantContent); return ValueTask.CompletedTask; }
    public ValueTask<string> OnPreCompressAsync(IReadOnlyList<JsonObject> messages, CancellationToken cancellationToken = default) { Received.Add(messages[0].ToJsonString()); return ValueTask.FromResult(""); }
    public ValueTask OnSessionEndAsync(IReadOnlyList<JsonObject> messages, CancellationToken cancellationToken = default) { Received.Add(messages[0].ToJsonString()); return ValueTask.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
sealed class EmptyRag : IRagService
{
    public Task<IReadOnlyList<MemoryHit>> RetrieveAsync(RagQuery query, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MemoryHit>>([]);
}
sealed class FixtureExtractor : IMemoryExtractor
{
    public bool Fail { get; set; }
    public IReadOnlyList<ChatMessage> Input { get; private set; } = [];
    public Task<IReadOnlyList<ExtractedMemory>> ExtractAsync(IReadOnlyList<ChatMessage> recentTurns, CancellationToken cancellationToken = default)
    {
        Input = recentTurns;
        if (Fail) throw new IOException("fixture extraction failure");
        return Task.FromResult<IReadOnlyList<ExtractedMemory>>([new ExtractedMemory { Content = "User prefers tea.", Key = "drink-preference" }]);
    }
}
sealed class DelayedProvider : IMemoryProvider
{
    public string Name => "slow";
    public int PreCompressCheckpointApiVersion => 2;
    public bool IsAvailable() => true;
    public ValueTask InitializeAsync(string id, MemoryProviderContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public IReadOnlyList<JsonObject> GetToolSchemas() => [];
    public async ValueTask<string> OnPreCompressAsync(IReadOnlyList<JsonObject> messages, CancellationToken cancellationToken = default)
    { await Task.Delay(80, cancellationToken); return ""; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

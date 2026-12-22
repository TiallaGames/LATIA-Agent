using LLATIA.Agent.Engine;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Routing;

var output = LocalLlamaRoute.OutputReservation(262144);
if (output != 16384 || LocalLlamaRoute.OutputReservation(8192) != 4096)
    throw new Exception("Increasing input context consumed the local routing budget with an oversized output reservation.");
var metadata = new ModelMetadata("custom", "local", 262144, 131072, true, false, true, "local-gguf", ModelMetadataSource.LocalCache);
var route = new ProviderRuntimeRoute("custom", "local", "http://127.0.0.1:1234/v1", ModelProviderApiMode.ChatCompletions,
    metadata.ContextWindow, output, RequestedProvider: LocalLlamaRoute.PresetName);
var candidate = new AdaptiveProviderCandidate("custom/local", route, null!, metadata, true, true, 18);
var source = new LocalModelResourceSnapshot(16, 1.5, 12, "Qwen4-35B-A3B", 0) { ResidentContextTokens = 262144 };
var policy = new AdaptiveRoutingPolicy { MaxConcurrentLocalRequests = 1 };
var balanced = new LocalRuntimeResourcePolicySnapshot("balanced", 1, 1, 131072, 100, 1, 0, true, "fixture");
var scheduler = new LocalModelResourceScheduler(() => source, () => balanced);
if (scheduler.ContextLimitTokens != 131072)
    throw new Exception("The context compressor cannot see the active local resource window.");
var preview = scheduler.Preview(candidate, policy, 5669 + output);
if (!preview.Allowed || preview.EstimatedRequestVramGb != 0.125)
    throw new Exception("An already allocated Strata context or draft head was charged again as a 32 GiB KV allocation.");
if (scheduler.Preview(candidate, policy, 131073).Allowed)
    throw new Exception("The configured local context policy was bypassed.");
var other = candidate with { Route = route with { RequestedProvider = "custom:other-runtime" } };
if (scheduler.Preview(other, policy, 20000).Allowed)
    throw new Exception("An unrelated local model borrowed the owned runtime's memory allocation.");
source = source with { ResidentContextTokens = 32768 };
if (scheduler.Preview(candidate, policy, 20000).Allowed)
    throw new Exception("A larger context was admitted before it was allocated.");
source = source with { ResidentContextTokens = 262144 };
await using (var lease = await scheduler.AcquireAsync(candidate, policy, CancellationToken.None, 20000))
{
    if (!scheduler.Preview(candidate, policy, 20000).WillQueue || scheduler.Snapshot().ActiveRequests != 1)
        throw new Exception("The resident runtime no longer enforced bounded concurrency.");
}
if (scheduler.Snapshot().ActiveRequests != 0 || scheduler.Snapshot().TrackedVramGb != 12)
    throw new Exception("A released local request leaked a memory reservation.");
Console.WriteLine("PASS 256K local output reservation, preallocated Strata context, privacy-preserving routing, context limits, unrelated runtime isolation and concurrency leases");

source = source with { TrackedVramGb = 15.8, ResidentManagesMemory = true };
if (!scheduler.Preview(candidate, policy, 20000).Allowed)
    throw new Exception("A resident shared runtime was blocked by counting existing voice/model allocations against a second safety reserve.");
await using (var lease = await scheduler.AcquireAsync(candidate, policy, CancellationToken.None, 20000))
    if (!scheduler.Preview(candidate, policy, 20000).WillQueue)
        throw new Exception("The managed runtime bypassed bounded concurrency.");
if (scheduler.Preview(other, policy, 20000).Allowed)
    throw new Exception("An unrelated endpoint borrowed the Strata managed memory budget.");
source = source with { ResidentManagesMemory = false };
if (scheduler.Preview(candidate, policy, 20000).Allowed)
    throw new Exception("The unmanaged runtime lost its VRAM safety checks.");
Console.WriteLine("PASS managed resident/voice coexistence, foreign endpoint isolation and unmanaged VRAM safety");

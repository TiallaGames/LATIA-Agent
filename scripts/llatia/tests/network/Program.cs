using System.Reflection;
using System.Runtime.Loader;
using LLATIA.Agent.Config;
using LLATIA.Agent.Network;

var runtime = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (_, name) => {
    var candidate = Path.Combine(runtime, name.Name + ".dll");
    return File.Exists(candidate) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate) : null;
};
var temporary = Path.Combine(Path.GetTempPath(), "llatia-network-probe-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
try {
    var home = AgentHome.Resolve(environment: new Dictionary<string, string?> { [AgentHome.HomeEnvironmentVariable] = temporary });
    var config = await AgentConfigSnapshot.LoadAsync(home, processEnvironment: new Dictionary<string, string?>());
    var broker = DesktopNetworkPolicyFactory.Create(config, home);
    var request = new NetworkRequestContext {
        Uri = new Uri("https://tiallagames.com/inference/v1/chat/completions"),
        Method = "POST", Purpose = NetworkPurpose.ProviderInference,
        ToolName = "provider", DataClassification = NetworkDataClassification.Credential,
        RequestedMaximumDownloadBytes = 64L * 1024 * 1024,
    };
    var decision = await broker.AuthorizeAsync(request);
    if (!decision.Allowed || decision.Constraints is null) throw new Exception("TIALLA route denied");
    var limit = decision.Constraints.MaximumDownloadBytes;
    if (args.Contains("--expect-old")) {
        if (limit != 2L * 1024 * 1024) throw new Exception("Unexpected baseline");
    } else if (limit < (16L * 1024 * 1024 + 2) / 3 * 4 + 1024 * 1024 || limit > 24L * 1024 * 1024)
        throw new Exception("TIALLA response budget cannot carry relay audio with framing overhead");
    var streamType = typeof(BrokeredHttpMessageHandler).GetNestedType("LengthLimitedReadStream", BindingFlags.NonPublic)!;
    Stream Limited(long maximum, int bytes = 3 * 1024 * 1024) => (Stream)Activator.CreateInstance(streamType, new MemoryStream(new byte[bytes]), maximum)!;
    using (var stream = Limited(args.Contains("--expect-old") ? 24L * 1024 * 1024 : limit))
        await stream.CopyToAsync(Stream.Null);
    try {
        using var excessive = Limited(limit, checked((int)limit + 1024));
        await excessive.CopyToAsync(Stream.Null);
        throw new Exception("Response ceiling was not enforced");
    } catch (HttpRequestException) { }
    if (decision.Constraints.MaximumRedirectHops != 0) throw new Exception("Redirect policy changed");
    if ((await broker.AuthorizeAsync(request with { Method = "DELETE" })).Allowed)
        throw new Exception("Unexpected HTTP method allowed");
    Console.WriteLine($"TIALLA response budget: {limit / 1024 / 1024} MiB; 3 MiB read and streaming ceiling passed; redirect/method restrictions retained.");
} finally { Directory.Delete(temporary, recursive: true); }

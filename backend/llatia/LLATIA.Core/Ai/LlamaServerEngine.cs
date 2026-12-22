using System.Runtime.CompilerServices;
using System.Text;
using LLATIA.Core.Ai.Providers;

namespace LLATIA.Core.Ai;

public sealed class LlamaServerEngine : IAiStructuredEngine
{
    private readonly LlamaEngineOptions _options;
    private readonly SharedModelHost? _host;
    private readonly bool _ownsProcess;
    private LlamaServerProcess? _owned;
    private bool _disposed;

    public LlamaServerEngine(LlamaEngineOptions options)
        : this(options, host: null)
    {
    }

    public LlamaServerEngine(LlamaEngineOptions options, SharedModelHost? host)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _host = host;
        _ownsProcess = host is null;
    }

    public AiEngineKind Kind => AiEngineKind.Local;
    public string ModelId => Path.GetFileNameWithoutExtension(_options.ModelPath);
    public int ContextSize => (int)_options.ContextSize;
    public string RuntimeName => Process?.RuntimeName ?? "llama.cpp";
    public bool IsReady => !_disposed && Process is { IsReady: true };
    public AiFinishReason LastFinishReason { get; private set; }

    public static string Executable => ResolveExecutable()
        ?? Path.Combine(AppContext.BaseDirectory, "llama-server", OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");

    public static string? FindExecutable() => ResolveExecutable() ?? StrataRuntime.Models().FirstOrDefault()?.LauncherPath;

    public static bool IsExecutableAvailable => FindExecutable() is not null;

    public static bool RequiresServer(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) return false;
        if (StrataRuntime.Find(modelPath) is not null) return true;
        var architecture = GgufArchitecture.TryRead(modelPath);
        if (!string.IsNullOrWhiteSpace(architecture))
            return architecture.Equals("qwen4exp", StringComparison.OrdinalIgnoreCase);
        return Path.GetFileName(modelPath).Contains("qwen4", StringComparison.OrdinalIgnoreCase);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsReady) return;

        if (_host is not null)
        {
            await _host.EnsureServerAsync(_options, cancellationToken).ConfigureAwait(false);
            return;
        }

        _owned = new LlamaServerProcess();
        await _owned.StartAsync(_options, enableEmbeddings: false, cancellationToken).ConfigureAwait(false);
    }

    public int CountTokens(string? text) => Process?.CountTokens(text) ?? 0;

    public async IAsyncEnumerable<AiStructuredStreamChunk> InferStructuredStreamAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!IsReady) throw new InvalidOperationException("本地模型尚未就绪。");
        var process = Process ?? throw new InvalidOperationException("本地模型尚未就绪。");
        var endpoint = new AiProviderEndpoint
        {
            Id = new("latia-owned-local"),
            Kind = AiProviderKind.LocalOpenAiCompatible,
            Enabled = true,
            BaseUrl = process.BaseUrl + "/v1",
            ModelId = process.RuntimeName == "Strata" ? "strata" : "latia-local",
            TimeoutSeconds = 600,
            CapabilityOverrides = AiProviderCapabilities.ToolsNative
        };
        var input = new AiProviderRequest
        {
            Messages = request.Messages,
            SystemPrompt = request.SystemPrompt,
            Sampling = request.Sampling,
            Tools = request.Tools,
            ToolChoice = request.ToolChoice,
            LocalThinking = request.Reasoning?.Enabled ?? false,
            LocalReasoningEffort = request.Reasoning?.Enabled == true ? request.Reasoning.Effort is "low" or "high" or "xhigh" ? request.Reasoning.Effort : "high" : "off",
            ToolCallMode = request.ToolCallMode
        };
        await foreach (var item in new OpenAiCompatibleAdapter(process.Http).StreamAsync(endpoint, process.ApiKey, input, cancellationToken).ConfigureAwait(false))
        {
            if (item.Error is not null) throw new InvalidOperationException("本地推理失败：" + item.Error.Message);
            if (item.IsFinal) LastFinishReason = item.FinishReason ?? AiFinishReason.Unknown;
            yield return new AiStructuredStreamChunk
            {
                TextDelta = item.TextDelta,
                ReasoningDelta = item.ReasoningDelta,
                IsFinal = item.IsFinal,
                FinishReason = item.FinishReason,
                ToolCalls = item.ToolCalls,
                PromptTokens = item.Usage?.PromptTokens,
                CompletionTokens = item.Usage?.CompletionTokens,
                TotalTokens = item.Usage?.TotalTokens
            };
        }
    }

    public async IAsyncEnumerable<string> InferStreamAsync(AiChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in InferStructuredStreamAsync(request, cancellationToken).ConfigureAwait(false))
            if (chunk.TextDelta.Length > 0) yield return chunk.TextDelta;
    }

    public async Task<AiStructuredResponse> CompleteStructuredAsync(AiChatRequest request, CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder();
        AiStructuredStreamChunk? final = null;
        await foreach (var chunk in InferStructuredStreamAsync(request, cancellationToken).ConfigureAwait(false))
        {
            text.Append(chunk.TextDelta);
            if (chunk.IsFinal) final = chunk;
        }
        return new AiStructuredResponse { Text = text.ToString(), FinishReason = final?.FinishReason ?? LastFinishReason, ToolCalls = final?.ToolCalls ?? Array.Empty<AiToolCall>() };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsProcess && _owned is not null)
            await _owned.DisposeAsync().ConfigureAwait(false);
        _owned = null;
    }

    internal static string? ResolveExecutable(bool preferGpu = false)
    {
        var gpu = Environment.GetEnvironmentVariable("LLATIA_LLAMA_SERVER_GPU_EXECUTABLE");
        if (preferGpu && !string.IsNullOrWhiteSpace(gpu) && File.Exists(gpu)) return Path.GetFullPath(gpu);
        var configured = Environment.GetEnvironmentVariable("LLATIA_LLAMA_SERVER_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return Path.GetFullPath(configured);

        foreach (var candidate in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "llama-server", OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server"),
            Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server")
        })
        {
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    private LlamaServerProcess? Process => _host?.Server ?? _owned;
}

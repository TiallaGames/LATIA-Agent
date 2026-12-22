using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Ai;

internal sealed class LlamaServerProcess : IAsyncDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly Queue<string> _errors = new();
    private Process? _process;
    private StrataServerProcess? _strata;
    private IDisposable? _lifetime;
    private string? _keyFile;
    private bool _disposed;

    public LlamaEngineOptions Options { get; private set; } = null!;
    public string BaseUrl { get; private set; } = "";
    public string ApiKey { get; private set; } = "";
    public string RuntimeName => _strata is null ? "llama.cpp" : "Strata";
    public HttpClient Http => _strata?.Http ?? _http;
    public bool IsReady => !_disposed && (_strata?.IsReady ?? (_process is { HasExited: false } && BaseUrl.Length > 0));

    public async Task StartAsync(LlamaEngineOptions options, bool enableEmbeddings, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Options = options ?? throw new ArgumentNullException(nameof(options));

        var files = GgufModelFiles.Inspect(options.ModelPath);
        if (StrataRuntime.Find(files.Path) is not null)
        {
            _strata = new StrataServerProcess();
            await _strata.StartAsync(options, enableEmbeddings, cancellationToken).ConfigureAwait(false);
            BaseUrl = _strata.BaseUrl;
            ApiKey = _strata.ApiKey;
            return;
        }
        var executable = LlamaServerEngine.ResolveExecutable(options.GpuLayerCount > 0)
            ?? throw new FileNotFoundException("本地推理需要 llama.cpp C++ 运行时，请安装包含 llama-server 的 LATIA。", LlamaServerEngine.Executable);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        ApiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _keyFile = Path.Combine(Path.GetTempPath(), "latia-model-" + Guid.NewGuid().ToString("N") + ".key");
        await File.WriteAllTextAsync(_keyFile, ApiKey, cancellationToken).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var name in start.Environment.Keys.Where(key => key.StartsWith("LLAMA_ARG_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);

        foreach (var arg in BuildArguments(options, files, port, enableEmbeddings))
            start.ArgumentList.Add(arg);

        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += (_, _) => { };
        _process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { } line)
            {
                lock (_errors)
                {
                    if (_errors.Count >= 24) _errors.Dequeue();
                    _errors.Enqueue(LLATIA.Trust.SecretRedactor.Redact(line));
                }
            }
        };
        _process.Start();
        if (OperatingSystem.IsWindows()) _lifetime = InferenceJob.Attach(_process);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (_process.HasExited)
            {
                lock (_errors) throw new InvalidOperationException("本地模型进程启动失败：" + string.Join("\n", _errors));
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/health");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
                using var check = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                check.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await _http.SendAsync(request, check.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) break;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }

            await Task.Delay(250, deadline.Token).ConfigureAwait(false);
        }

        BaseUrl = $"http://127.0.0.1:{port}";
    }

    public int CountTokens(string? text)
    {
        if (_strata is not null) return _strata.CountTokens(text);
        if (string.IsNullOrEmpty(text) || !IsReady) return 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/tokenize");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            request.Content = new StringContent(JsonSerializer.Serialize(new { content = text }), Encoding.UTF8, "application/json");
            using var response = _http.Send(request);
            if (!response.IsSuccessStatusCode) return Math.Max(1, text.Length / 4);
            using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
            if (doc.RootElement.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Array)
                return tokens.GetArrayLength();
        }
        catch
        {
        }

        return Math.Max(1, text.Length / 4);
    }

    public async Task<float[]?> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        if (_strata is not null) return null;
        if (!IsReady || string.IsNullOrWhiteSpace(text)) return null;
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v1/embeddings");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { model = "latia-local", input = text }),
            Encoding.UTF8,
            "application/json");
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return null;
        var embedding = data[0].GetProperty("embedding");
        if (embedding.ValueKind != JsonValueKind.Array) return null;
        var vector = new float[embedding.GetArrayLength()];
        var i = 0;
        foreach (var item in embedding.EnumerateArray())
            vector[i++] = item.GetSingle();
        return vector;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_strata is not null) await _strata.DisposeAsync().ConfigureAwait(false);
        BaseUrl = "";
        if (_process is { } process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (InvalidOperationException) { }
            catch (TimeoutException) { }
            process.Dispose();
        }
        _lifetime?.Dispose();
        _http.Dispose();
        if (_keyFile is not null)
        {
            try { File.Delete(_keyFile); } catch (IOException) { }
        }
    }

    private IEnumerable<string> BuildArguments(LlamaEngineOptions options, GgufModelFiles files, int port, bool enableEmbeddings)
    {
        yield return "--model";
        yield return files.Path;
        yield return "--alias";
        yield return "latia-local";
        yield return "--host";
        yield return "127.0.0.1";
        yield return "--port";
        yield return port.ToString();
        yield return "--ctx-size";
        yield return Math.Max(256u, options.ContextSize).ToString();
        yield return "--parallel";
        yield return "1";
        yield return "--api-key-file";
        yield return _keyFile!;
        yield return "--no-webui";
        yield return "--no-ui-mcp-proxy";
        yield return "--jinja";
        yield return "--reasoning-format";
        yield return "deepseek";
        yield return "--flash-attn";
        yield return options.FlashAttention ? "on" : "off";
        yield return "--batch-size";
        yield return Math.Max(1, options.BatchSize).ToString();
        yield return "--ubatch-size";
        yield return Math.Max(1u, options.UBatchSize).ToString();

        if (enableEmbeddings)
        {
            yield return "--embeddings";
            yield return "--pooling";
            yield return "mean";
        }

        var kCache = !string.IsNullOrWhiteSpace(options.KCacheType) ? options.KCacheType : options.KvCacheType;
        if (!string.IsNullOrWhiteSpace(kCache))
        {
            yield return "--cache-type-k";
            yield return kCache.Trim().ToLowerInvariant();
        }

        var vCache = !string.IsNullOrWhiteSpace(options.VCacheType) ? options.VCacheType : options.KvCacheType;
        if (!string.IsNullOrWhiteSpace(vCache))
        {
            yield return "--cache-type-v";
            yield return vCache.Trim().ToLowerInvariant();
        }

        if (options.Threads is { } threads and > 0)
        {
            yield return "--threads";
            yield return threads.ToString();
        }

        if (!string.IsNullOrWhiteSpace(options.LoraAdapterPath) && File.Exists(options.LoraAdapterPath))
        {
            yield return "--lora-scaled";
            yield return options.LoraAdapterPath + ":" + options.LoraScale.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (options.GpuLayerCount <= 0)
        {
            yield return "--device";
            yield return "none";
            yield return "--n-gpu-layers";
            yield return "0";
        }
        else
        {
            yield return "--n-gpu-layers";
            yield return options.GpuLayerCount.ToString();
            yield return "--fit";
            yield return "on";
            yield return "--fit-target";
            yield return "2048";
            if (ShouldKeepExpertsOnCpu(options))
            {
                if (options.MoeCpuLayers > 0)
                {
                    yield return "--n-cpu-moe";
                    yield return options.MoeCpuLayers.ToString();
                }
                else
                {
                    yield return "--cpu-moe";
                }
            }
        }

        var projector = files.ProjectorPath ?? FindSiblingProjector(files.Path);
        if (!string.IsNullOrWhiteSpace(projector) && File.Exists(projector))
        {
            yield return "--mmproj";
            yield return projector;
        }
        else
        {
            yield return "--no-mmproj";
        }
    }

    private static bool ShouldKeepExpertsOnCpu(LlamaEngineOptions options)
    {
        var overrideValue = Environment.GetEnvironmentVariable("LLATIA_LLAMA_SERVER_CPU_MOE");
        if (overrideValue is "0" or "false" or "off") return false;
        if (overrideValue is "1" or "true" or "on") return true;
        if (options.MoeCpuLayers > 0) return true;
        return LlamaServerEngine.RequiresServer(options.ModelPath);
    }

    private static string? FindSiblingProjector(string modelPath)
    {
        var directory = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
        return Directory.EnumerateFiles(directory, "mmproj*.gguf").OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }
}

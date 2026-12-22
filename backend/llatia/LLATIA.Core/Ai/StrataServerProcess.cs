using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Ai;

internal sealed class StrataServerProcess : IAsyncDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly Queue<string> _errors = new();
    private readonly TokenCountCache _tokenCounts = new();
    private Process? _process;
    private IDisposable? _lifetime;
    private string? _runtimeConfiguration;
    private bool _disposed;

    public LlamaEngineOptions Options { get; private set; } = null!;
    public string BaseUrl { get; private set; } = "";
    public string ApiKey { get; private set; } = "";
    public string RuntimeName => "Strata";
    public HttpClient Http => _http;
    public bool IsReady => !_disposed && _process is { HasExited: false } && BaseUrl.Length > 0;

    public async Task StartAsync(LlamaEngineOptions options, bool enableEmbeddings, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Options = options ?? throw new ArgumentNullException(nameof(options));

        var files = GgufModelFiles.Inspect(options.ModelPath);
        var strata = StrataRuntime.Find(files.Path);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        ApiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        try
        {
        if (strata is null)
            throw new NotSupportedException("本地文本推理仅支持已注册的 Strata 模型，请先转换并注册模型。");
        if (enableEmbeddings || !string.IsNullOrWhiteSpace(options.LoraAdapterPath))
            throw new NotSupportedException("Strata 文本运行时不支持独立 GGUF 嵌入或 LoRA。");
        if (options.GpuLayerCount <= 0)
            throw new NotSupportedException("Strata 需要 GPU，请更改旧版仅 CPU 设置。");
        for (var attempt = 0; ; attempt++)
        {
        var prepared = await StrataRuntime.PrepareAsync(strata, options.ContextSize, port, ApiKey, cancellationToken, disableMtp: attempt > 0).ConfigureAwait(false);
        var start = prepared.Start;
        _runtimeConfiguration = prepared.Configuration;
        try
        {
        cancellationToken.ThrowIfCancellationRequested();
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
        // The bridge owns no model. Its independently leased owner establishes
        // the native process job; a workspace job must not capture that owner.
        if (OperatingSystem.IsWindows() && !start.Environment.ContainsKey("LATIA_SHARED_STRATA")) _lifetime = InferenceJob.Attach(_process);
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
        break;
        }
        catch (Exception) when ((prepared.NeuralMtp || prepared.Arena) && attempt == 0 && !cancellationToken.IsCancellationRequested)
        {
            await StopRuntimeAsync().ConfigureAwait(false);
            lock (_errors) _errors.Clear();
        }
        }
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public int CountTokens(string? text)
    {
        if (string.IsNullOrEmpty(text) || !IsReady) return 0;
        if (_tokenCounts.TryGet(text, out var cached)) return cached;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v1/messages/count_tokens");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            var payload = JsonSerializer.Serialize(new { model = "strata", messages = new[] { new { role = "user", content = text } } });
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = _http.Send(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return FallbackTokenCount(text);
            using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
            if (doc.RootElement.TryGetProperty("input_tokens", out var count))
                return RememberTokenCount(text, count.GetInt32());
        }
        catch
        {
        }

        return FallbackTokenCount(text);
    }

    private int FallbackTokenCount(string text) => Math.Max(1, Encoding.UTF8.GetByteCount(text));
    private int RememberTokenCount(string text, int tokens)
    {
        if (!_disposed) _tokenCounts.Put(text, tokens);
        return tokens;
    }

    public Task<float[]?> EmbedAsync(string text, CancellationToken cancellationToken) => Task.FromResult<float[]?>(null);

    private async Task StopRuntimeAsync()
    {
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
            _process = null;
        }
        _lifetime?.Dispose();
        _lifetime = null;
        if (_runtimeConfiguration is not null)
        {
            try { File.Delete(_runtimeConfiguration); } catch (IOException) { }
            _runtimeConfiguration = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _tokenCounts.Dispose();
        await StopRuntimeAsync().ConfigureAwait(false);
        _http.Dispose();
    }

}

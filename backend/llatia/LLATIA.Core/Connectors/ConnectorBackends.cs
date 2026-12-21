
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agentic;
using LLATIA.Core.Text;

namespace LLATIA.Core.Connectors;

internal sealed record RawConnectorTool(string Name, string Description, bool ReadOnly, string? InputSchema = null);

internal sealed record RawConnectorResource(string Uri, string Name, string? Description);

internal sealed record RawConnectorPrompt(string Name, string? Description);

internal interface IConnectorBackend : IAsyncDisposable
{
    Task StartAsync(CancellationToken ct);
    Task<IReadOnlyList<RawConnectorTool>> ListToolsAsync(CancellationToken ct);
    Task<IReadOnlyList<RawConnectorResource>> ListResourcesAsync(CancellationToken ct);
    Task<IReadOnlyList<RawConnectorPrompt>> ListPromptsAsync(CancellationToken ct);
    Task<string> CallToolAsync(string toolName, JsonElement arguments, CancellationToken ct);
    Task StopAsync();
    string? StderrTail { get; }
}

internal sealed class InternalConnectorBackend : IConnectorBackend
{
    private readonly Dictionary<string, IAgenticTool> _tools;

    public InternalConnectorBackend(IEnumerable<IAgenticTool> tools)
        => _tools = tools.ToDictionary(t => t.Name, t => t, StringComparer.OrdinalIgnoreCase);

    public string? StderrTail => null;

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<RawConnectorTool>> ListToolsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RawConnectorTool>>(
            _tools.Values.Select(t => new RawConnectorTool(t.Name, t.Definition.Description, ReadOnly: true)).ToArray());

    public Task<IReadOnlyList<RawConnectorResource>> ListResourcesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RawConnectorResource>>(Array.Empty<RawConnectorResource>());

    public Task<IReadOnlyList<RawConnectorPrompt>> ListPromptsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RawConnectorPrompt>>(Array.Empty<RawConnectorPrompt>());

    public async Task<string> CallToolAsync(string toolName, JsonElement arguments, CancellationToken ct)
    {
        if (!_tools.TryGetValue(toolName, out var tool))
            return $"Unknown internal tool '{toolName}'.";
        return await tool.InvokeAsync(arguments, ct).ConfigureAwait(false);
    }

    public Task StopAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class McpStdioBackend : IConnectorBackend
{
    private readonly AgentConnectorConfig _config;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _stderrGate = new();
    private readonly StringBuilder _stderr = new();

    private Process? _proc;
    private System.IO.StreamWriter? _stdin;
    private CancellationTokenSource? _life;
    private Task? _readTask;
    private int _nextId;
    private volatile bool _disposed;

    public McpStdioBackend(AgentConnectorConfig config) => _config = config;

    public string? StderrTail { get { lock (_stderrGate) return _stderr.Length == 0 ? null : _stderr.ToString(); } }

    public async Task StartAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.Command))
            throw new InvalidOperationException("Connector has no 'command' configured.");

        var psi = new ProcessStartInfo
        {
            FileName = _config.Command!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        Utf8Text.ConfigureRedirectedStandardStreams(psi);
        foreach (var a in _config.Args) psi.ArgumentList.Add(a);
        foreach (var kv in _config.Env) psi.Environment[kv.Key] = kv.Value;

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start the connector process.");
        _stdin = _proc.StandardInput;
        _life = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoopAsync(_proc.StandardOutput));
        _ = Task.Run(() => DrainStderrAsync(_proc.StandardError));

        var initParams = new Dictionary<string, object?>
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new Dictionary<string, object?>(),
            ["clientInfo"] = new Dictionary<string, object?> { ["name"] = "LLATIA", ["version"] = "1.0" }
        };
        await RpcAsync("initialize", initParams, _config.StartupTimeoutMs, ct).ConfigureAwait(false);
        await NotifyAsync("notifications/initialized").ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RawConnectorTool>> ListToolsAsync(CancellationToken ct)
    {
        var result = await RpcAsync("tools/list", new Dictionary<string, object?>(), _config.StartupTimeoutMs, ct).ConfigureAwait(false);
        var tools = new List<RawConnectorTool>();
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("tools", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in arr.EnumerateArray())
            {
                var name = t.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var desc = t.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                string? schema = null;
                if (t.TryGetProperty("inputSchema", out var sch) && sch.ValueKind == JsonValueKind.Object)
                {
                    var raw = sch.GetRawText();
                    schema = raw.Length > 8192 ? null : raw;
                }
                tools.Add(new RawConnectorTool(name!, desc, ReadOnly: false, schema));
            }
        }
        return tools;
    }

    public async Task<IReadOnlyList<RawConnectorResource>> ListResourcesAsync(CancellationToken ct)
    {
        var outp = new List<RawConnectorResource>();
        try
        {
            var result = await RpcAsync("resources/list", new Dictionary<string, object?>(), _config.StartupTimeoutMs, ct).ConfigureAwait(false);
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("resources", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var r in arr.EnumerateArray())
                {
                    var uri = r.TryGetProperty("uri", out var u) ? u.GetString() : null;
                    if (string.IsNullOrWhiteSpace(uri)) continue;
                    var name = r.TryGetProperty("name", out var n) ? n.GetString() ?? uri! : uri!;
                    var desc = r.TryGetProperty("description", out var d) ? d.GetString() : null;
                    outp.Add(new RawConnectorResource(uri!, name, desc));
                }
        }
        catch {                                                                                           }
        return outp;
    }

    public async Task<IReadOnlyList<RawConnectorPrompt>> ListPromptsAsync(CancellationToken ct)
    {
        var outp = new List<RawConnectorPrompt>();
        try
        {
            var result = await RpcAsync("prompts/list", new Dictionary<string, object?>(), _config.StartupTimeoutMs, ct).ConfigureAwait(false);
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("prompts", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var p in arr.EnumerateArray())
                {
                    var name = p.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var desc = p.TryGetProperty("description", out var d) ? d.GetString() : null;
                    outp.Add(new RawConnectorPrompt(name!, desc));
                }
        }
        catch {                                                                   }
        return outp;
    }

    public async Task<string> CallToolAsync(string toolName, JsonElement arguments, CancellationToken ct)
    {
        var args = arguments.ValueKind == JsonValueKind.Object ? (object)arguments : new Dictionary<string, object?>();
        var p = new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = args };
        var result = await RpcAsync("tools/call", p, _config.ToolTimeoutMs, ct).ConfigureAwait(false);
        return ExtractTextContent(result);
    }

    public Task StopAsync()
    {
        Cleanup();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Cleanup();
        return ValueTask.CompletedTask;
    }

    private async Task<JsonElement> RpcAsync(string method, object @params, int timeoutMs, CancellationToken ct)
    {
        if (_disposed || _stdin is null) throw new InvalidOperationException("Connector is not running.");

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Max(1000, timeoutMs));
        using var reg = timeoutCts.Token.Register(() => { if (_pending.TryRemove(id, out var t)) t.TrySetCanceled(); });

        var payload = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params };
        var msg = JsonSerializer.Serialize(payload);

        await _writeLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        try { await _stdin.WriteLineAsync(msg).ConfigureAwait(false); await _stdin.FlushAsync().ConfigureAwait(false); }
        finally { _writeLock.Release(); }

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task NotifyAsync(string method)
    {
        if (_stdin is null) return;
        var payload = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["method"] = method };
        var msg = JsonSerializer.Serialize(payload);
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try { await _stdin.WriteLineAsync(msg).ConfigureAwait(false); await _stdin.FlushAsync().ConfigureAwait(false); }
        catch {                                }
        finally { _writeLock.Release(); }
    }

    private async Task ReadLoopAsync(System.IO.StreamReader stdout)
    {
        try
        {
            string? line;
            while ((line = await stdout.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); } catch { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id)) continue;
                    if (!_pending.TryRemove(id, out var tcs)) continue;

                    if (root.TryGetProperty("error", out var err))
                    {
                        var em = err.TryGetProperty("message", out var m) ? m.GetString() : null;
                        tcs.TrySetException(new InvalidOperationException(em ?? "MCP server returned an error."));
                    }
                    else if (root.TryGetProperty("result", out var res))
                        tcs.TrySetResult(res.Clone());
                    else
                        tcs.TrySetResult(default);
                }
            }
        }
        catch {                                      }
        finally
        {
            foreach (var kv in _pending) kv.Value.TrySetException(new InvalidOperationException("MCP connection closed."));
            _pending.Clear();
        }
    }

    private async Task DrainStderrAsync(System.IO.StreamReader stderr)
    {
        try
        {
            string? line;
            while ((line = await stderr.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                lock (_stderrGate)
                {
                    _stderr.Append(line).Append('\n');
                    if (_stderr.Length > 2048) _stderr.Remove(0, _stderr.Length - 2048);
                }
            }
        }
        catch {              }
    }

    private static string ExtractTextContent(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return result.ToString();
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return result.ToString();

        var sb = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                sb.Append(txt.GetString()).Append('\n');
        }
        var text = sb.ToString().Trim();
        return text.Length > 0 ? text : "(connector returned no text content)";
    }

    private void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        try { _life?.Cancel(); } catch { }
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.Kill(entireProcessTree: true);
            }
        }
        catch {                   }
        try { _proc?.Dispose(); } catch { }
        try { _writeLock.Dispose(); } catch { }
        foreach (var kv in _pending) kv.Value.TrySetCanceled();
        _pending.Clear();
    }
}

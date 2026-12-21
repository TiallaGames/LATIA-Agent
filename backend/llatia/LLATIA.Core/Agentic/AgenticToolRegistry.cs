
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Agentic;

public sealed record ParsedToolCall(string ToolName, JsonElement Arguments);

public enum ToolCallParseStatus
{
    None = 0,
    Parsed,
    MalformedJson,
    UnknownTool
}

public sealed record ToolCallParseResult(
    ToolCallParseStatus Status,
    ParsedToolCall? Call,
    string Reason,
    string? ToolName = null)
{
    public bool Parsed => Status == ToolCallParseStatus.Parsed && Call is not null;
    public bool ShouldRetry => Status is ToolCallParseStatus.MalformedJson or ToolCallParseStatus.UnknownTool;
}

public sealed class AgenticToolRegistry
{
    private readonly Dictionary<string, IAgenticTool> _byName;
    private readonly AgenticSearchOptions _options;
    private readonly Func<IEnumerable<IAgenticTool>>? _dynamicTools;
    private readonly Func<string, bool>? _toolGate;

    private readonly ToolObservationBoundary? _boundary;

    public AgenticToolRegistry(IEnumerable<IAgenticTool> tools, AgenticSearchOptions options,
        Func<IEnumerable<IAgenticTool>>? dynamicTools = null, Func<string, bool>? toolGate = null,
        ToolObservationBoundary? boundary = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _dynamicTools = dynamicTools;
        _toolGate = toolGate;
        _boundary = boundary;
        _byName = new Dictionary<string, IAgenticTool>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tools) _byName[t.Name] = t;
    }

    public bool HasBoundary => _boundary is not null;

    public string RenderEnvelope(ToolObservationEnvelope envelope)
        => _boundary?.Render(envelope) ?? envelope.Observation.Content;

    private Dictionary<string, IAgenticTool> CurrentMap()
    {
        if (_dynamicTools is null && _toolGate is null) return _byName;

        var map = new Dictionary<string, IAgenticTool>(_byName, StringComparer.OrdinalIgnoreCase);
        if (_dynamicTools is not null)
        {
            IEnumerable<IAgenticTool>? extra = null;
            try { extra = _dynamicTools(); } catch {                                                      }
            if (extra is not null)
                foreach (var t in extra)
                    if (t is not null && !map.ContainsKey(t.Name)) map[t.Name] = t;
        }

        if (_toolGate is not null)
        {
            try
            {
                List<string>? hidden = null;
                foreach (var name in map.Keys)
                    if (!_toolGate(name)) (hidden ??= new List<string>()).Add(name);
                if (hidden is not null)
                    foreach (var name in hidden) map.Remove(name);
            }
            catch {                                                               }
        }
        return map;
    }

    public bool HasTools => _byName.Count > 0 || CurrentMap().Count > 0;
    public IReadOnlyCollection<IAgenticTool> Tools => CurrentMap().Values;

    public IReadOnlyList<string> AllToolNamesUnfiltered
    {
        get
        {
            var seen = new HashSet<string>(_byName.Keys, StringComparer.OrdinalIgnoreCase);
            var names = new List<string>(seen);
            if (_dynamicTools is not null)
            {
                IEnumerable<IAgenticTool>? extra = null;
                try { extra = _dynamicTools(); } catch {                   }
                if (extra is not null)
                    foreach (var t in extra)
                        if (t is not null && seen.Add(t.Name)) names.Add(t.Name);
            }
            return names;
        }
    }

    public IReadOnlyList<ToolDefinition> Definitions
    {
        get
        {
            var map = CurrentMap();
            var list = new List<ToolDefinition>(map.Count);
            foreach (var t in map.Values) list.Add(t.Definition);
            return list;
        }
    }

    public string RenderCatalog()
    {
        var sb = new StringBuilder();
        foreach (var t in CurrentMap().Values)
            sb.Append(t.Definition.ToPromptCatalogEntry()).Append('\n');
        return sb.ToString().TrimEnd();
    }


    public async Task<string> DispatchAsync(string toolName, JsonElement arguments, CancellationToken ct = default)
        => await DispatchAsync(toolName, arguments, _options.MaxToolResultChars, ct).ConfigureAwait(false);

    public async Task<string> DispatchAsync(string toolName, JsonElement arguments, int maxResultChars, CancellationToken ct = default)
    {
        if (_boundary is not null)
        {
            var envelope = await DispatchEnvelopedAsync(toolName, arguments, maxResultChars, ct).ConfigureAwait(false);
            return _boundary.Render(envelope);
        }

        var map = CurrentMap();
        if (!map.TryGetValue(toolName ?? string.Empty, out var tool))
            return $"Unknown tool '{toolName}'. Available tools: {string.Join(", ", map.Keys)}.";

        string result;
        try
        {
            result = await tool.InvokeAsync(arguments, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return $"Tool '{toolName}' raised an error: {ex.Message}"; }

        return Truncate(result ?? string.Empty, NormalizeResultCap(maxResultChars));
    }

    public async Task<ToolObservationEnvelope> DispatchEnvelopedAsync(string toolName, JsonElement arguments, CancellationToken ct = default)
        => await DispatchEnvelopedAsync(toolName, arguments, _options.MaxToolResultChars, ct).ConfigureAwait(false);

    public async Task<ToolObservationEnvelope> DispatchEnvelopedAsync(string toolName, JsonElement arguments, int maxResultChars, CancellationToken ct = default)
    {
        if (_boundary is null) throw new InvalidOperationException("Tool observation boundary is not wired.");
        var map = CurrentMap();
        var source = ClassifySource(toolName ?? string.Empty);

        if (!map.TryGetValue(toolName ?? string.Empty, out var tool))
            return _boundary.Wrap(toolName ?? "?",
                $"Unknown tool '{toolName}'. Available tools: {string.Join(", ", map.Keys)}.",
                source with { Trust = ToolObservationTrustLevel.TrustedSystem }, isError: true);

        string result;
        try
        {
            result = await tool.InvokeAsync(arguments, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return _boundary.Wrap(toolName!, $"Tool '{toolName}' raised an error: {ex.GetType().Name}: {ex.Message}", source, isError: true);
        }

        return _boundary.Wrap(toolName!, Truncate(result ?? string.Empty, NormalizeResultCap(maxResultChars)), source);
    }

    private ToolObservationSource ClassifySource(string toolName) => toolName.ToLowerInvariant() switch
    {
        "read_file" or "list_files" or "search_files" =>
            new ToolObservationSource(toolName, ToolObservationTrustLevel.FileUntrusted) { PermissionCategory = "Files" },
        "search_memory" or "recall_conversation" =>
            new ToolObservationSource(toolName, ToolObservationTrustLevel.Memory) { PermissionCategory = "Memory" },
        "web_search" =>
            new ToolObservationSource(toolName, ToolObservationTrustLevel.WebUntrusted) { PermissionCategory = "Network" },
        var n when n.StartsWith("browser", StringComparison.Ordinal) =>
            new ToolObservationSource(toolName, ToolObservationTrustLevel.BrowserUntrusted) { PermissionCategory = "Browser" },
        "delegate_to_subagent" =>
            new ToolObservationSource(toolName, ToolObservationTrustLevel.UnknownUntrusted) { PermissionCategory = "Agentic" },
        _ when !_byName.ContainsKey(toolName) =>
            new ToolObservationSource(toolName, ToolObservationTrustLevel.ConnectorUntrusted) { PermissionCategory = "Connector" },
        _ =>
            new ToolObservationSource(toolName, ToolObservationTrustLevel.UnknownUntrusted),
    };

    private static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        return text[..maxChars] + $"\n… [truncated at {maxChars} chars; narrow your query or paginate]";
    }

    private int NormalizeResultCap(int maxChars)
        => Math.Clamp(maxChars > 0 ? maxChars : _options.MaxToolResultChars, 400, 64_000);


    public bool TryParseToolCall(string? modelOutput, out ParsedToolCall? call)
    {
        call = null;
        if (string.IsNullOrWhiteSpace(modelOutput)) return false;

        var text = StripCodeFences(modelOutput);
        var map = CurrentMap();

        foreach (var candidate in EnumerateJsonObjects(text))
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(candidate); }
            catch { continue; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var name = ReadStringProp(root, "tool") ?? ReadStringProp(root, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!map.ContainsKey(name!)) continue;

                var arguments = ExtractArguments(root);
                call = new ParsedToolCall(name!, arguments);
                return true;
            }
        }
        return false;
    }

    public ToolCallParseResult ParseToolCall(string? modelOutput)
    {
        if (string.IsNullOrWhiteSpace(modelOutput))
            return new ToolCallParseResult(ToolCallParseStatus.None, null, "empty model output");

        var text = StripCodeFences(modelOutput);
        var map = CurrentMap();
        ToolCallParseResult? firstProblem = null;
        var looksLikeToolAttempt = LooksLikeToolCallAttempt(text);

        foreach (var candidate in EnumerateJsonObjects(text))
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(candidate); }
            catch
            {
                firstProblem ??= new ToolCallParseResult(ToolCallParseStatus.MalformedJson, null,
                    "found a brace-delimited object, but it was not valid JSON");
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var name = ReadStringProp(root, "tool") ?? ReadStringProp(root, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!map.ContainsKey(name!))
                {
                    firstProblem ??= new ToolCallParseResult(ToolCallParseStatus.UnknownTool, null,
                        $"unknown tool '{name}'", name);
                    continue;
                }

                var arguments = ExtractArguments(root);
                return new ToolCallParseResult(ToolCallParseStatus.Parsed,
                    new ParsedToolCall(name!, arguments), "parsed", name);
            }
        }

        if (firstProblem is not null) return firstProblem;
        if (looksLikeToolAttempt)
            return new ToolCallParseResult(ToolCallParseStatus.MalformedJson, null,
                "the response looked like a tool call, but no complete valid JSON object was found");
        return new ToolCallParseResult(ToolCallParseStatus.None, null, "plain answer");
    }

    private static bool LooksLikeToolCallAttempt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("\"tool\"", StringComparison.OrdinalIgnoreCase)
            || text.Contains("'tool'", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\"arguments\"", StringComparison.OrdinalIgnoreCase)
            || text.Contains("'arguments'", StringComparison.OrdinalIgnoreCase)
            || text.Contains("tool_call", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadStringProp(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static JsonElement ExtractArguments(JsonElement root)
    {
        JsonElement argEl = default;
        var found = root.TryGetProperty("arguments", out argEl) || root.TryGetProperty("parameters", out argEl);
        if (!found) return EmptyObject();

        if (argEl.ValueKind == JsonValueKind.Object) return argEl.Clone();

        if (argEl.ValueKind == JsonValueKind.String)
        {
            var s = argEl.GetString();
            if (!string.IsNullOrWhiteSpace(s))
            {
                try
                {
                    using var inner = JsonDocument.Parse(s);
                    if (inner.RootElement.ValueKind == JsonValueKind.Object) return inner.RootElement.Clone();
                }
                catch {                                        }
            }
        }
        return EmptyObject();
    }

    private static JsonElement EmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private static string StripCodeFences(string text)
    {
        if (!text.Contains("```")) return text;
        var sb = new StringBuilder(text.Length);
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal)) continue;
            sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    private static IEnumerable<string> EnumerateJsonObjects(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '{') continue;

            var depth = 0;
            var inString = false;
            var escaped = false;
            var end = -1;
            for (var j = i; j < text.Length; j++)
            {
                var c = text[j];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                if (c == '"') { inString = true; }
                else if (c == '{') { depth++; }
                else if (c == '}') { depth--; if (depth == 0) { end = j; break; } }
            }

            if (end < 0) yield break;
            yield return text.Substring(i, end - i + 1);
            i = end;
        }
    }
}

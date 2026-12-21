
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Memory.Prompts;

public enum MemoryPromptId
{
    Extractor = 0,
    Synthesizer = 1,
    PersonalContext = 2,
    Retrieval = 3,
    Summary = 4
}

public enum MemoryPromptOutput
{
    Json = 0,
    Markdown = 1,
    Text = 2
}

public sealed record MemoryPromptDescriptor(
    MemoryPromptId Id,
    string FileName,
    string SchemaVersionTag,
    MemoryPromptOutput Output,
    IReadOnlyList<string> RequiredPlaceholders);

public sealed record MemoryPromptStatus(
    MemoryPromptId Id,
    string FileName,
    bool Loaded,
    string? Error,
    IReadOnlyList<string> MissingPlaceholders,
    IReadOnlyList<string> UndeclaredPlaceholders)
{
    public bool Ok => Loaded && Error is null && MissingPlaceholders.Count == 0 && UndeclaredPlaceholders.Count == 0;
}

public sealed record MemoryPromptLibraryOptions
{
    public string? Directory { get; init; }

    public string RelativeRoot { get; init; } = Path.Combine("config", "prompts", "memory");

    public int WalkUpLevels { get; init; } = 6;
}

public interface IMemoryPromptLibrary
{
    string? ResolvedDirectory { get; }

    bool IsAvailable(MemoryPromptId id);

    MemoryPromptDescriptor Describe(MemoryPromptId id);

    MemoryPromptStatus GetStatus(MemoryPromptId id);

    IReadOnlyList<MemoryPromptStatus> GetAllStatus();

    string? TryRender(MemoryPromptId id, IReadOnlyDictionary<string, string> values);
}

public sealed class MemoryPromptLibrary : IMemoryPromptLibrary
{
    private static readonly Regex PlaceholderRx =
        new(@"\{\{\s*(?<name>[A-Za-z0-9_]+)\s*\}\}", RegexOptions.Compiled);

    public static readonly IReadOnlyList<MemoryPromptDescriptor> Descriptors = new[]
    {
        new MemoryPromptDescriptor(MemoryPromptId.Extractor, "memory-extractor.v1.prompt.md",
            "memory-extractor.v1", MemoryPromptOutput.Json,
            new[] { "current_date", "transcript", "existing_memory_summary_json", "source_metadata_json", "policy_summary_json" }),

        new MemoryPromptDescriptor(MemoryPromptId.Synthesizer, "memory-synthesizer.v1.prompt.md",
            "memory-synthesizer.v1", MemoryPromptOutput.Json,
            new[] { "current_date", "existing_memories_json", "candidates_json", "user_controls_json", "curator_policy_json" }),

        new MemoryPromptDescriptor(MemoryPromptId.PersonalContext, "personal-memory-context.v1.prompt.md",
            "personal-memory-context.v1", MemoryPromptOutput.Text,
            new[] { "selected_memories", "user_message" }),

        new MemoryPromptDescriptor(MemoryPromptId.Retrieval, "memory-retrieval.v1.prompt.md",
            "memory-retrieval.v1", MemoryPromptOutput.Json,
            new[] { "user_message", "recent_context", "memory_policy_json", "current_date" }),

        new MemoryPromptDescriptor(MemoryPromptId.Summary, "memory-summary.v1.prompt.md",
            "memory-summary.v1", MemoryPromptOutput.Markdown,
            new[] { "active_memories_json", "user_controls_json", "current_date" }),
    };

    private readonly Dictionary<MemoryPromptId, MemoryPromptDescriptor> _byId =
        Descriptors.ToDictionary(d => d.Id);
    private readonly Dictionary<MemoryPromptId, string> _templates = new();
    private readonly Dictionary<MemoryPromptId, MemoryPromptStatus> _status = new();

    public string? ResolvedDirectory { get; }

    public MemoryPromptLibrary(MemoryPromptLibraryOptions? options = null)
    {
        var opts = options ?? new MemoryPromptLibraryOptions();
        ResolvedDirectory = ResolveDirectory(opts);
        foreach (var d in Descriptors)
            _status[d.Id] = Load(d, ResolvedDirectory);
    }

    public MemoryPromptDescriptor Describe(MemoryPromptId id) => _byId[id];

    public bool IsAvailable(MemoryPromptId id) =>
        _status.TryGetValue(id, out var s) && s.Ok && _templates.ContainsKey(id);

    public MemoryPromptStatus GetStatus(MemoryPromptId id) => _status[id];

    public IReadOnlyList<MemoryPromptStatus> GetAllStatus() =>
        Descriptors.Select(d => _status[d.Id]).ToList();

    public string? TryRender(MemoryPromptId id, IReadOnlyDictionary<string, string> values)
    {
        if (!IsAvailable(id) || !_templates.TryGetValue(id, out var template)) return null;
        ArgumentNullException.ThrowIfNull(values);

        var missing = false;
        var rendered = PlaceholderRx.Replace(template, m =>
        {
            var name = m.Groups["name"].Value;
            if (values.TryGetValue(name, out var v)) return v ?? string.Empty;
            missing = true;
            return m.Value;
        });
        return missing ? null : rendered;
    }

    private MemoryPromptStatus Load(MemoryPromptDescriptor d, string? dir)
    {
        var empty = Array.Empty<string>();
        if (dir is null)
            return new MemoryPromptStatus(d.Id, d.FileName, false,
                "templates directory not found", empty, empty);

        var path = Path.Combine(dir, d.FileName);
        string text;
        try
        {
            if (!File.Exists(path))
                return new MemoryPromptStatus(d.Id, d.FileName, false, "file not found", empty, empty);
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return new MemoryPromptStatus(d.Id, d.FileName, false, ex.GetType().Name, empty, empty);
        }

        if (string.IsNullOrWhiteSpace(text))
            return new MemoryPromptStatus(d.Id, d.FileName, false, "file empty", empty, empty);

        var found = PlaceholderRx.Matches(text).Select(m => m.Groups["name"].Value)
            .Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

        var missing = d.RequiredPlaceholders.Where(p => !found.Contains(p)).ToList();
        var undeclared = found.Where(f => !d.RequiredPlaceholders.Contains(f)).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var ok = missing.Count == 0 && undeclared.Count == 0;
        if (ok) _templates[d.Id] = text;

        return new MemoryPromptStatus(d.Id, d.FileName, true,
            ok ? null : "placeholder contract mismatch", missing, undeclared);
    }

    private static string? ResolveDirectory(MemoryPromptLibraryOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.Directory) && Directory.Exists(opts.Directory))
            return opts.Directory;

        foreach (var anchor in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(anchor)) continue;

            string? cur = anchor;
            for (var i = 0; i <= opts.WalkUpLevels && cur is not null; i++)
            {
                var candidate = Path.Combine(cur, opts.RelativeRoot);
                if (Directory.Exists(candidate)) return candidate;
                cur = Path.GetDirectoryName(cur.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }
        return null;
    }
}

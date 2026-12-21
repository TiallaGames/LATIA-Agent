using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Text;

namespace LLATIA.Agent.Engine;

internal sealed class ProviderStreamBlockAssembler
{
    private const int ThinkMarkupScanIntervalMilliseconds = 64;
    private const int ToolDraftPublishIntervalMilliseconds = 50;

    private readonly bool _publishVisibleText;
    private readonly StringBuilder _rawText = new();
    private readonly StringBuilder _nativeReasoning = new();
    private readonly List<JsonObject> _providerStateItems = [];
    private readonly List<string> _publishedThinkText = [];
    private readonly HashSet<int> _openCommentaryStreams = [];
    private readonly SortedDictionary<int, ProviderToolCallAccumulator> _calls = [];
    private readonly StreamingResponsePreview _responsePreview = new();
    private readonly MutableProviderUsage _usage = new();
    private ThinkMarkupParseResult _parsedText = ThinkMarkupParser.Parse(null);
    private bool _parseDirty;
    private bool _toolPhaseTextFlushed;
    private bool _hasNativeReasoning;
    private bool _hasCommentary;
    private bool _sawFinish;
    private bool _completed;
    private long _lastThinkScanAt;
    private string _finishReason = "stop";
    private ProviderFailureEvent? _failure;

    public ProviderStreamBlockAssembler(bool publishVisibleText)
    {
        _publishVisibleText = publishVisibleText;
        StreamId = Guid.NewGuid().ToString("N");
    }

    public string StreamId { get; }

    public bool SawFinish => _sawFinish;

    public string FinishReason => _finishReason;

    public ProviderFailureEvent? Failure => _failure;

    public IReadOnlyList<ProviderBlockUpdate> Apply(ModelStreamEvent streamEvent)
    {
        ArgumentNullException.ThrowIfNull(streamEvent);
        ObjectDisposedException.ThrowIf(_completed, this);

        var updates = new List<ProviderBlockUpdate>();
        switch (streamEvent)
        {
            case ProviderFailureEvent failure:
                _failure = failure;
                break;

            case TextDeltaEvent delta:
                _rawText.Append(delta.Text);
                _parseDirty = true;
                ScanText(updates, force: false);
                break;

            case ReasoningDeltaEvent delta:
                _hasNativeReasoning = true;
                _nativeReasoning.Append(delta.Text);
                if (delta.Text.Length > 0)
                {
                    updates.Add(ProviderBlockUpdate.Reasoning(
                        $"{StreamId}:native",
                        delta.Text,
                        source: "native"));
                }
                break;

            case CommentaryDeltaEvent delta:
                if (delta.Text.Length > 0)
                {
                    _hasCommentary = true;
                    _openCommentaryStreams.Add(delta.Index);
                    updates.Add(ProviderBlockUpdate.Commentary(
                        $"{StreamId}:commentary:{delta.Index}",
                        delta.Index,
                        delta.Text));
                }
                break;

            case CommentaryCompleteEvent complete:
                _openCommentaryStreams.Remove(complete.Index);
                updates.Add(ProviderBlockUpdate.CommentaryComplete(
                    $"{StreamId}:commentary:{complete.Index}",
                    complete.Index));
                break;

            case ProviderProgressEvent:
                break;

            case ProviderStateItemEvent state:
                _hasNativeReasoning = true;
                _providerStateItems.Add((JsonObject)state.Item.DeepClone());
                break;

            case ToolCallDeltaEvent delta:
                if (!_toolPhaseTextFlushed)
                {
                    _toolPhaseTextFlushed = true;
                    ScanText(updates, force: true);
                }

                if (!_calls.TryGetValue(delta.Index, out var accumulator))
                {
                    accumulator = new ProviderToolCallAccumulator(
                        delta.Index,
                        $"{StreamId}:tool:{delta.Index}");
                    _calls.Add(delta.Index, accumulator);
                }

                accumulator.Apply(delta);
                AddToolDraft(updates, accumulator, force: false);
                break;

            case UsageEvent usage:
                _usage.Set(usage.Usage);
                break;

            case FinishEvent finish:
                _finishReason = finish.Reason;
                _sawFinish = true;
                break;

            default:
                throw new ModelProviderException(
                    ModelProviderErrorKind.ProtocolError,
                    $"Unsupported model stream event: {streamEvent.GetType().Name}.");
        }

        return updates;
    }

    public ProviderStreamCompletion Complete(bool interrupted)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        _completed = true;

        var updates = new List<ProviderBlockUpdate>();
        ScanText(updates, force: true);

        if (!interrupted)
        {
            foreach (var accumulator in _calls.Values)
            {
                AddToolDraft(updates, accumulator, force: true);
            }
        }

        foreach (var commentaryIndex in _openCommentaryStreams.Order())
        {
            updates.Add(ProviderBlockUpdate.CommentaryComplete(
                $"{StreamId}:commentary:{commentaryIndex}",
                commentaryIndex));
        }
        _openCommentaryStreams.Clear();

        var nativeReasoning = _nativeReasoning.ToString();
        var completedToolCalls = _calls.Values
            .Where(call => call.CanComplete(interrupted, _finishReason))
            .Select(call => call.Build())
            .ToArray();
        return new ProviderStreamCompletion(
            _parsedText.VisibleText,
            JoinSegments(nativeReasoning, _parsedText.CombinedReasoning),
            nativeReasoning,
            interrupted ? "interrupted" : _finishReason,
            _usage.ToSummary(),
            completedToolCalls,
            _parsedText.Segments
                .Where(segment => !string.IsNullOrWhiteSpace(segment.Text))
                .ToArray(),
            _providerStateItems.ToArray(),
            _hasNativeReasoning,
            _hasCommentary,
            _usage.ReportedCost,
            _usage.ProviderApiCalls,
            _usage.HasReportedUsage,
            _failure,
            updates);
    }

    private void ScanText(ICollection<ProviderBlockUpdate> updates, bool force)
    {
        if (!_parseDirty && !force)
        {
            return;
        }

        if (_parseDirty)
        {
            var now = Stopwatch.GetTimestamp();
            if (!force
                && _lastThinkScanAt != 0L
                && Stopwatch.GetElapsedTime(_lastThinkScanAt, now).TotalMilliseconds
                   < ThinkMarkupScanIntervalMilliseconds)
            {
                return;
            }

            _lastThinkScanAt = now;
            _parsedText = ThinkMarkupParser.Parse(_rawText.ToString());
            _parseDirty = false;
        }

        if (_publishVisibleText)
        {
            var hasPreview = force
                ? _responsePreview.TryBuildImmediate(_parsedText.VisibleText, out var preview)
                : _responsePreview.TryBuild(_parsedText.VisibleText, out preview);
            if (hasPreview)
            {
                updates.Add(ProviderBlockUpdate.VisibleText(
                    preview.Text,
                    preview.Delta,
                    preview.ReplacesPrevious));
            }
        }

        for (var index = 0; index < _parsedText.Segments.Count; index++)
        {
            while (_publishedThinkText.Count <= index)
            {
                _publishedThinkText.Add(string.Empty);
            }

            var segment = _parsedText.Segments[index];
            var current = segment.Text;
            if (string.IsNullOrWhiteSpace(current)
                || string.Equals(current, _publishedThinkText[index], StringComparison.Ordinal))
            {
                continue;
            }

            var previous = _publishedThinkText[index];
            var replaces = !current.StartsWith(previous, StringComparison.Ordinal);
            updates.Add(ProviderBlockUpdate.Reasoning(
                $"{StreamId}:think:{index}",
                replaces ? current : current[previous.Length..],
                source: "think_markup",
                index,
                _parsedText.Segments.Count,
                replaces,
                replaces ? current : null,
                segment.IsComplete));
            _publishedThinkText[index] = current;
        }
    }

    private static void AddToolDraft(
        ICollection<ProviderBlockUpdate> updates,
        ProviderToolCallAccumulator accumulator,
        bool force)
    {
        if (!accumulator.ShouldPublishDraft(force, ToolDraftPublishIntervalMilliseconds))
        {
            return;
        }

        updates.Add(ProviderBlockUpdate.CreateToolDraft(
            accumulator.Index,
            accumulator.DraftId,
            accumulator.Id,
            accumulator.Name,
            accumulator.ArgumentCharacters,
            accumulator.BuildDraftDisplay()));
        accumulator.MarkDraftPublished();
    }

    private static string JoinSegments(string existing, string next)
    {
        if (string.IsNullOrWhiteSpace(existing)) return next;
        if (string.IsNullOrWhiteSpace(next)) return existing;
        return existing.TrimEnd() + "\n\n" + next.TrimStart();
    }
}

internal enum ProviderBlockUpdateKind
{
    VisibleText,
    Reasoning,
    Commentary,
    CommentaryComplete,
    ToolDraft,
}

internal sealed record ProviderBlockUpdate
{
    public required ProviderBlockUpdateKind Kind { get; init; }
    public string? SegmentId { get; init; }
    public int? Index { get; init; }
    public int? Count { get; init; }
    public string? Source { get; init; }
    public string? Text { get; init; }
    public string? Delta { get; init; }
    public bool Replace { get; init; }
    public bool IsComplete { get; init; }
    public string? DraftId { get; init; }
    public string? ToolCallId { get; init; }
    public string? ToolName { get; init; }
    public int ArgumentCharacters { get; init; }
    public ToolCallDraftDisplay? ToolDraft { get; init; }

    public static ProviderBlockUpdate VisibleText(string text, string delta, bool replace) => new()
    {
        Kind = ProviderBlockUpdateKind.VisibleText,
        Text = text,
        Delta = delta,
        Replace = replace,
    };

    public static ProviderBlockUpdate Reasoning(
        string segmentId,
        string delta,
        string source,
        int? index = null,
        int? count = null,
        bool replace = false,
        string? text = null,
        bool isComplete = false) => new()
    {
        Kind = ProviderBlockUpdateKind.Reasoning,
        SegmentId = segmentId,
        Delta = delta,
        Source = source,
        Index = index,
        Count = count,
        Replace = replace,
        Text = text,
        IsComplete = isComplete,
    };

    public static ProviderBlockUpdate Commentary(string segmentId, int index, string delta) => new()
    {
        Kind = ProviderBlockUpdateKind.Commentary,
        SegmentId = segmentId,
        Index = index,
        Delta = delta,
    };

    public static ProviderBlockUpdate CommentaryComplete(string segmentId, int index) => new()
    {
        Kind = ProviderBlockUpdateKind.CommentaryComplete,
        SegmentId = segmentId,
        Index = index,
        IsComplete = true,
    };

    public static ProviderBlockUpdate CreateToolDraft(
        int index,
        string draftId,
        string? toolCallId,
        string? toolName,
        int argumentCharacters,
        ToolCallDraftDisplay draft) => new()
    {
        Kind = ProviderBlockUpdateKind.ToolDraft,
        Index = index,
        DraftId = draftId,
        ToolCallId = toolCallId,
        ToolName = toolName,
        ArgumentCharacters = argumentCharacters,
        ToolDraft = draft,
    };
}

internal sealed record ProviderStreamCompletion(
    string Text,
    string Reasoning,
    string NativeReasoning,
    string FinishReason,
    ModelUsageSummary Usage,
    IReadOnlyList<AssembledToolCall> ToolCalls,
    IReadOnlyList<ThinkMarkupSegment> ThinkSegments,
    IReadOnlyList<JsonObject> ProviderStateItems,
    bool HasNativeReasoning,
    bool HasCommentary,
    UsageCostResult? ReportedCost,
    long ApiCalls,
    bool HasReportedUsage,
    ProviderFailureEvent? Failure,
    IReadOnlyList<ProviderBlockUpdate> Updates);

internal sealed record AssembledToolCall(
    int Index,
    string Id,
    string Name,
    string RawArguments,
    string DraftId);

internal sealed class ProviderToolCallAccumulator
{
    private readonly StringBuilder _arguments = new();
    private readonly StringBuilder _previewArguments = new();
    private JsonNode? _initialArguments;
    private string? _initialArgumentsPreview;
    private int _initialArgumentCharacters;
    private int _draftVersion;
    private int _publishedDraftVersion = -1;
    private int _lastPublishedArgumentCharacters = -1;
    private long _lastDraftPublishTick;

    public ProviderToolCallAccumulator(int index, string draftId)
    {
        Index = index;
        DraftId = draftId;
    }

    public int Index { get; }

    public string DraftId { get; }

    public string? Id { get; private set; }

    public string? Name { get; private set; }

    public int ArgumentCharacters => _arguments.Length > 0
        ? _arguments.Length
        : _initialArgumentCharacters;

    private bool RequiresSuccessfulTerminal { get; set; }

    private bool IsConfirmed { get; set; }

    public void Apply(ToolCallDeltaEvent delta)
    {
        var changed = false;
        RequiresSuccessfulTerminal |= delta.RequiresSuccessfulTerminal;
        IsConfirmed |= delta.ConfirmsCall;
        if (delta.Id is not null && !string.Equals(delta.Id, Id, StringComparison.Ordinal))
        {
            Id = delta.Id;
            changed = true;
        }

        if (delta.Name is not null && !string.Equals(delta.Name, Name, StringComparison.Ordinal))
        {
            Name = delta.Name;
            changed = true;
        }

        if (delta.InitialArguments is not null)
        {
            _initialArguments = delta.InitialArguments.DeepClone();
            var serialized = _initialArguments.ToJsonString();
            _initialArgumentCharacters = serialized.Length;
            _initialArgumentsPreview = serialized.Length
                <= StreamingToolCallPreview.MaximumBufferedArgumentCharacters
                ? serialized
                : serialized[..StreamingToolCallPreview.MaximumBufferedArgumentCharacters];
            changed = true;
        }

        if (delta.ArgumentsSnapshot is not null)
        {
            _arguments.Clear();
            _previewArguments.Clear();
            _initialArguments = null;
            _initialArgumentsPreview = null;
            _initialArgumentCharacters = 0;
            if (delta.ArgumentsSnapshot.Length > 0)
            {
                _arguments.Append(delta.ArgumentsSnapshot);
                _previewArguments.Append(
                    delta.ArgumentsSnapshot.AsSpan(
                        0,
                        Math.Min(
                            StreamingToolCallPreview.MaximumBufferedArgumentCharacters,
                            delta.ArgumentsSnapshot.Length)));
            }

            changed = true;
        }

        if (!string.IsNullOrEmpty(delta.ArgumentsDelta))
        {
            _arguments.Append(delta.ArgumentsDelta);
            var remaining = StreamingToolCallPreview.MaximumBufferedArgumentCharacters
                            - _previewArguments.Length;
            if (remaining > 0)
            {
                _previewArguments.Append(
                    delta.ArgumentsDelta.AsSpan(
                        0,
                        Math.Min(remaining, delta.ArgumentsDelta.Length)));
            }

            changed = true;
        }

        if (changed)
        {
            _draftVersion++;
        }
    }

    public bool CanComplete(bool interrupted, string finishReason)
        => IsConfirmed
           || !RequiresSuccessfulTerminal
           || (!interrupted
               && string.Equals(finishReason, "tool_calls", StringComparison.OrdinalIgnoreCase));

    public bool ShouldPublishDraft(bool force, int minimumIntervalMilliseconds)
    {
        if (string.IsNullOrWhiteSpace(Name) || _draftVersion == _publishedDraftVersion)
        {
            return false;
        }

        if (force
            || _publishedDraftVersion < 0
            || (_lastPublishedArgumentCharacters == 0 && ArgumentCharacters > 0))
        {
            return true;
        }

        return Environment.TickCount64 - _lastDraftPublishTick
               >= minimumIntervalMilliseconds;
    }

    public ToolCallDraftDisplay BuildDraftDisplay()
    {
        var arguments = _previewArguments.Length > 0
            ? _previewArguments.ToString()
            : _initialArgumentsPreview ?? string.Empty;
        return StreamingToolCallPreview.Build(
            Name,
            arguments,
            ArgumentCharacters,
            ArgumentCharacters > arguments.Length);
    }

    public void MarkDraftPublished()
    {
        _publishedDraftVersion = _draftVersion;
        _lastPublishedArgumentCharacters = ArgumentCharacters;
        _lastDraftPublishTick = Environment.TickCount64;
    }

    public AssembledToolCall Build()
    {
        var raw = _arguments.Length > 0
            ? _arguments.ToString()
            : _initialArguments?.ToJsonString() ?? "{}";
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = "{}";
        }

        return new AssembledToolCall(
            Index,
            string.IsNullOrWhiteSpace(Id) ? $"call_{Index}" : Id,
            Name ?? string.Empty,
            raw,
            DraftId);
    }
}

internal sealed class MutableProviderUsage
{
    private ModelUsageSummary _usage = new(0, 0, 0);

    public UsageCostResult? ReportedCost { get; private set; }

    public long ProviderApiCalls { get; private set; } = 1;

    public bool HasReportedUsage { get; private set; }

    public void Set(ModelUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        _usage = new ModelUsageSummary(
            Math.Max(0, usage.InputTokens ?? 0),
            Math.Max(0, usage.OutputTokens ?? 0),
            Math.Max(0, usage.TotalTokens
                        ?? (usage.InputTokens ?? 0)
                        + (usage.OutputTokens ?? 0)
                        + (usage.CacheReadTokens ?? 0)
                        + (usage.CacheWriteTokens ?? 0)),
            Math.Max(0, usage.CacheReadTokens ?? 0),
            Math.Max(0, usage.CacheWriteTokens ?? 0),
            Math.Max(0, usage.ReasoningTokens ?? 0));
        ReportedCost = usage.Cost;
        ProviderApiCalls = Math.Max(1, usage.ApiCalls);
        HasReportedUsage = true;
    }

    public ModelUsageSummary ToSummary() => _usage;
}


using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;

namespace LLATIA.Agent.Tools;

public sealed class ClarifyToolService
{
    public const int MaxChoices = 4;
    public const int MaxQuestions = 5;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromHours(1);

    private const string RecommendedLabel = "(Recommended)";
    private readonly IAgentEventBus _events;
    private readonly TimeSpan _timeout;
    private readonly ConcurrentDictionary<string, PendingClarification> _pending =
        new(StringComparer.Ordinal);

    public ClarifyToolService(
        IAgentEventBus events,
        TimeSpan? timeout = null)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
    }

    public int PendingCount => _pending.Count;

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "clarify",
            "clarify",
            Schema(),
            HandleAsync,
            IsAsync: true));
    }

    public async ValueTask<string> RequestAsync(
        string sessionId,
        string question,
        IReadOnlyList<string>? choices = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var result = await HandleAsync(
            new ToolCall(
                Guid.NewGuid().ToString("N"),
                "clarify",
                new JsonObject
                {
                    ["question"] = question,
                    ["choices"] = ToJsonArray(choices),
                },
                string.Empty),
            new ToolExecutionContext(sessionId, Environment.CurrentDirectory, 0),
            cancellationToken).ConfigureAwait(false);
        if (result.IsError)
        {
            throw new InvalidOperationException(result.Content);
        }

        var payload = JsonNode.Parse(result.Content) as JsonObject;
        return payload?["user_response"]?.GetValue<string>() ?? string.Empty;
    }

    public bool Respond(string requestId, string? response)
    {
        if (string.IsNullOrWhiteSpace(requestId)
            || !_pending.TryGetValue(requestId, out var pending)
            || pending.Questions.Count != 1)
        {
            return false;
        }

        return RespondQuestion(requestId, pending.Questions[0].WireId, response);
    }

    public bool RespondQuestion(
        string requestId,
        string questionId,
        string? response,
        string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(requestId)
            || string.IsNullOrWhiteSpace(questionId)
            || !_pending.TryGetValue(requestId, out var pending)
            || !string.IsNullOrWhiteSpace(sessionId)
            && !string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal)
            || !pending.QuestionIds.Contains(questionId))
        {
            return false;
        }

        lock (pending.Gate)
        {
            if (pending.Completion.Task.IsCompleted)
            {
                return false;
            }

            pending.Answers[questionId] = response ?? string.Empty;
            if (pending.Answers.Count == pending.Questions.Count)
            {
                return pending.Completion.TrySetResult(
                    new ClarificationResolution(
                        new Dictionary<string, string>(pending.Answers, StringComparer.Ordinal)));
            }

            return true;
        }
    }

    public int ClearSession(string sessionId)
    {
        var released = 0;
        foreach (var pair in _pending)
        {
            if (!string.Equals(pair.Value.SessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            lock (pair.Value.Gate)
            {
                if (pair.Value.Completion.Task.IsCompleted)
                {
                    continue;
                }

                var answers = new Dictionary<string, string>(
                    pair.Value.Answers,
                    StringComparer.Ordinal);
                if (pair.Value.Completion.TrySetResult(new ClarificationResolution(answers)))
                {
                    released++;
                }
            }
        }

        return released;
    }

    private async ValueTask<ToolResult> HandleAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ClarificationQuestion> questions;
        bool isBatch;
        try
        {
            (questions, isBatch) = ParseQuestions(call.Arguments);
        }
        catch (ArgumentException exception)
        {
            return Error("clarify: " + exception.Message);
        }

        var requestId = Guid.NewGuid().ToString("N")[..8];
        var pending = new PendingClarification(
            context.SessionId,
            questions,
            new HashSet<string>(questions.Select(item => item.WireId), StringComparer.Ordinal),
            new TaskCompletionSource<ClarificationResolution>(
                TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_pending.TryAdd(requestId, pending))
        {
            return Error("clarify: could not register the request.");
        }

        try
        {
            await _events.PublishAsync(
                new AgentEvent(
                    AgentEventType.ClarifyRequest,
                    context.SessionId,
                    JsonSerializer.SerializeToElement(
                        BuildRequestPayload(requestId, questions, isBatch))),
                cancellationToken).ConfigureAwait(false);

            ClarificationResolution resolution;
            var timedOut = false;
            try
            {
                resolution = await pending.Completion.Task.WaitAsync(
                    _timeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                timedOut = true;
                lock (pending.Gate)
                {
                    resolution = new ClarificationResolution(
                        new Dictionary<string, string>(pending.Answers, StringComparer.Ordinal));
                    pending.Completion.TrySetResult(resolution);
                }
                await PublishExpireAsync(context.SessionId, requestId).ConfigureAwait(false);
            }

            if (!isBatch && timedOut)
            {
                return Error(
                    $"clarify: no response was received within {(int)_timeout.TotalSeconds} seconds.");
            }

            var payload = isBatch
                ? BuildBatchResult(questions, resolution.Answers, timedOut)
                : BuildSingleResult(questions[0], resolution.Answers);
            return new ToolResult(
                payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private async ValueTask PublishExpireAsync(string sessionId, string requestId)
    {
        try
        {
            await _events.PublishAsync(
                new AgentEvent(
                    AgentEventType.ClarifyExpire,
                    sessionId,
                    JsonSerializer.SerializeToElement(new
                    {
                        request_id = requestId,
                        status = "expired",
                    })),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static (IReadOnlyList<ClarificationQuestion> Questions, bool IsBatch)
        ParseQuestions(JsonObject arguments)
    {
        if (arguments["questions"] is { } questionsNode)
        {
            if (questionsNode is not JsonArray questionsArray)
            {
                throw new ArgumentException("questions must be an array of question objects.");
            }

            if (questionsArray.Count > 0)
            {
                if (questionsArray.Count > MaxQuestions)
                {
                    throw new ArgumentException($"questions supports at most {MaxQuestions} items.");
                }

                var parsed = new List<ClarificationQuestion>(questionsArray.Count);
                for (var index = 0; index < questionsArray.Count; index++)
                {
                    var item = questionsArray[index];
                    JsonObject questionObject;
                    if (item is JsonValue scalar && scalar.TryGetValue<string>(out var bareQuestion))
                    {
                        questionObject = new JsonObject { ["question"] = bareQuestion };
                    }
                    else if (item is JsonObject objectQuestion)
                    {
                        questionObject = objectQuestion;
                    }
                    else
                    {
                        throw new ArgumentException(
                            $"questions[{index}] must be an object with a question.");
                    }

                    parsed.Add(ParseQuestion(questionObject, index));
                }

                return (parsed, true);
            }
        }

        var legacyQuestion = GetString(arguments, "question").Trim();
        if (legacyQuestion.Length == 0)
        {
            throw new ArgumentException(
                "no question provided; pass questions=[{question: '...'}].");
        }

        var legacyChoices = NormalizeChoices(arguments["choices"]);
        return (
            [new ClarificationQuestion(
                "q0",
                null,
                legacyQuestion,
                legacyChoices,
                GetBool(arguments, "multi_select") && legacyChoices is { Count: > 0 })],
            false);
    }

    private static ClarificationQuestion ParseQuestion(JsonObject item, int index)
    {
        var question = GetString(item, "question").Trim();
        if (question.Length == 0)
        {
            throw new ArgumentException(
                $"questions[{index}].question must be non-empty text.");
        }

        var choices = NormalizeChoices(item["choices"]);
        return new ClarificationQuestion(
            $"q{index}",
            NullIfEmpty(GetString(item, "id")),
            question,
            choices,
            GetBool(item, "multi_select") && choices is { Count: > 0 });
    }

    private static IReadOnlyList<string>? NormalizeChoices(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonArray array)
        {
            throw new ArgumentException("choices must be a list.");
        }

        var choices = array
            .Select(FlattenChoice)
            .Where(choice => !string.IsNullOrWhiteSpace(choice))
            .Take(MaxChoices)
            .ToArray();
        return choices.Length == 0 ? null : choices;
    }

    private static string FlattenChoice(JsonNode? node)
    {
        if (node is null)
        {
            return string.Empty;
        }

        if (node is JsonValue value)
        {
            return value.TryGetValue<string>(out var text)
                ? text?.Trim() ?? string.Empty
                : value.ToJsonString().Trim();
        }

        if (node is JsonObject item)
        {
            foreach (var key in new[] { "label", "description", "text", "title" })
            {
                var candidate = GetString(item, key).Trim();
                if (candidate.Length > 0)
                {
                    return candidate;
                }
            }

            return string.Empty;
        }

        return node is JsonArray nested
            ? string.Join(
                ' ',
                nested.Select(FlattenChoice).Where(value => !string.IsNullOrWhiteSpace(value)))
            : node.ToJsonString().Trim();
    }

    private static JsonObject BuildRequestPayload(
        string requestId,
        IReadOnlyList<ClarificationQuestion> questions,
        bool isBatch)
    {
        var payload = new JsonObject { ["request_id"] = requestId };
        if (!isBatch)
        {
            var question = questions[0];
            payload["question"] = question.Question;
            payload["choices"] = ToJsonArray(question.Choices);
            if (question.MultiSelect)
            {
                payload["multi_select"] = true;
            }

            return payload;
        }

        var batch = new JsonArray();
        foreach (var question in questions)
        {
            batch.Add(new JsonObject
            {
                ["qid"] = question.WireId,
                ["question"] = question.Question,
                ["choices"] = ToJsonArray(question.Choices),
                ["multi_select"] = question.MultiSelect,
            });
        }

        payload["questions"] = batch;
        return payload;
    }

    private static JsonObject BuildSingleResult(
        ClarificationQuestion question,
        IReadOnlyDictionary<string, string> answers)
    {
        answers.TryGetValue(question.WireId, out var raw);
        return new JsonObject
        {
            ["question"] = question.Question,
            ["choices_offered"] = ToJsonArray(question.Choices),
            ["user_response"] = NormalizeAnswer(question, raw),
        };
    }

    private static JsonObject BuildBatchResult(
        IReadOnlyList<ClarificationQuestion> questions,
        IReadOnlyDictionary<string, string> answers,
        bool timedOut)
    {
        var rows = new JsonArray();
        foreach (var question in questions)
        {
            answers.TryGetValue(question.WireId, out var raw);
            var row = new JsonObject
            {
                ["question"] = question.Question,
                ["choices_offered"] = ToJsonArray(question.Choices),
                ["user_response"] = string.IsNullOrWhiteSpace(raw)
                    ? JsonValue.Create(string.Empty)
                    : NormalizeAnswer(question, raw),
            };
            if (question.ModelId is { } modelId)
            {
                row["id"] = modelId;
            }
            rows.Add(row);
        }

        var payload = new JsonObject { ["responses"] = rows };
        if (timedOut)
        {
            payload["timed_out"] = true;
        }
        return payload;
    }

    private static JsonNode NormalizeAnswer(
        ClarificationQuestion question,
        string? raw)
    {
        if (!question.MultiSelect)
        {
            return JsonValue.Create(StripRecommended(raw ?? string.Empty))!;
        }

        var values = ParseMultiSelect(raw)
            .Select(StripRecommended)
            .Where(value => value.Length > 0)
            .Select(value => (JsonNode?)JsonValue.Create(value))
            .ToArray();
        return new JsonArray(values);
    }

    private static IReadOnlyList<string> ParseMultiSelect(string? response)
    {
        var raw = response?.Trim() ?? string.Empty;
        if (raw.StartsWith("[", StringComparison.Ordinal))
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonArray array)
                {
                    return array
                        .Select(item => item is JsonValue value
                                        && value.TryGetValue<string>(out var text)
                            ? text?.Trim()
                            : null)
                        .Where(item => !string.IsNullOrWhiteSpace(item))
                        .Cast<string>()
                        .ToArray();
                }
            }
            catch (JsonException)
            {
            }
        }

        return raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string StripRecommended(string value)
    {
        var stripped = value.Trim();
        return stripped.EndsWith(RecommendedLabel, StringComparison.OrdinalIgnoreCase)
            ? stripped[..^RecommendedLabel.Length].TrimEnd()
            : stripped;
    }

    private static IReadOnlyDictionary<string, string> SnapshotAnswers(
        PendingClarification pending)
    {
        lock (pending.Gate)
        {
            return new Dictionary<string, string>(pending.Answers, StringComparer.Ordinal);
        }
    }

    private static JsonArray? ToJsonArray(IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return null;
        }

        var result = new JsonArray();
        foreach (var value in values)
        {
            result.Add(value);
        }
        return result;
    }

    private static string GetString(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value && value.TryGetValue<string>(out var result)
            ? result ?? string.Empty
            : string.Empty;

    private static bool GetBool(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value
        && (value.TryGetValue<bool>(out var flag) && flag
            || value.TryGetValue<string>(out var text)
            && bool.TryParse(text, out var parsed)
            && parsed);

    private static string? NullIfEmpty(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static ToolResult Error(string message) =>
        new(
            new JsonObject
            {
                ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
            }.ToJsonString(),
            IsError: true);

    private static JsonObject Schema() =>
        new()
        {
            ["name"] = "clarify",
            ["description"] =
                $"Ask 1-{MaxQuestions} independent questions in one form. Put selectable options only in choices, recommended first; omit choices for free text. Use multi_select for multiple answers.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["questions"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["minItems"] = 1,
                        ["maxItems"] = MaxQuestions,
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["question"] = new JsonObject { ["type"] = "string" },
                                ["choices"] = new JsonObject
                                {
                                    ["type"] = "array",
                                    ["items"] = new JsonObject { ["type"] = "string" },
                                    ["maxItems"] = MaxChoices,
                                },
                                ["multi_select"] = new JsonObject { ["type"] = "boolean" },
                            },
                            ["required"] = new JsonArray("question"),
                        },
                    },
                },
                ["required"] = new JsonArray("questions"),
            },
        };

    private sealed record ClarificationQuestion(
        string WireId,
        string? ModelId,
        string Question,
        IReadOnlyList<string>? Choices,
        bool MultiSelect);

    private sealed record ClarificationResolution(
        IReadOnlyDictionary<string, string> Answers);

    private sealed class PendingClarification(
        string sessionId,
        IReadOnlyList<ClarificationQuestion> questions,
        HashSet<string> questionIds,
        TaskCompletionSource<ClarificationResolution> completion)
    {
        public string SessionId { get; } = sessionId;

        public IReadOnlyList<ClarificationQuestion> Questions { get; } = questions;

        public HashSet<string> QuestionIds { get; } = questionIds;

        public TaskCompletionSource<ClarificationResolution> Completion { get; } = completion;

        public object Gate { get; } = new();

        public Dictionary<string, string> Answers { get; } = new(StringComparer.Ordinal);
    }
}

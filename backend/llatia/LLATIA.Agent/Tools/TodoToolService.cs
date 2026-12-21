
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Memory;
using LLATIA.Agent.State;

namespace LLATIA.Agent.Tools;

public sealed class TodoToolService
{
    public const int MaxTodoContentCharacters = 4_000;
    public const int MaxTodoItems = 256;
    public const int MaxHydratedTodoResultCharacters = 512_000;
    public const string TruncationMarker = "… [truncated]";

    private static readonly HashSet<string> ValidStatuses =
        new(StringComparer.Ordinal)
        {
            "pending",
            "in_progress",
            "completed",
            "cancelled",
        };

    private readonly SessionDb? _sessions;
    private readonly ConcurrentDictionary<string, TodoStore> _stores =
        new(StringComparer.Ordinal);

    public TodoToolService(SessionDb? sessions = null)
    {
        _sessions = sessions;
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "todo",
            "todo",
            Schema(),
            HandleAsync,
            IsAsync: false));
    }

    public IReadOnlyList<TodoItem> Read(string sessionId) =>
        _stores.TryGetValue(sessionId, out var store)
            ? store.Read().Items
            : Array.Empty<TodoItem>();
    public async Task<IReadOnlyList<TodoItem>> ReadAsync(string sessionId,CancellationToken cancellationToken=default)
    {
        var store=_stores.GetOrAdd(sessionId,static _=>new TodoStore());
        await store.EnsureHydratedAsync(token=>LoadSnapshotAsync(sessionId,token),cancellationToken).ConfigureAwait(false);
        return store.Read().Items;
    }

    public string? FormatActiveForInjection(string sessionId) =>
        _stores.TryGetValue(sessionId, out var store)
            ? store.FormatActiveForInjection()
            : null;

    public IMemorySurface Decorate(IMemorySurface inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return new TodoMemorySurface(inner, this);
    }

    public void ClearSession(string sessionId) => _stores.TryRemove(sessionId, out _);

    private async ValueTask<ToolResult> HandleAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var store = _stores.GetOrAdd(context.SessionId, static _ => new TodoStore());
        try
        {
            await store.EnsureHydratedAsync(
                    token => LoadSnapshotAsync(context.SessionId, token),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Error($"todo: could not restore task state ({exception.GetType().Name}).");
        }

        TodoSnapshot snapshot;
        var todosNode = call.Arguments["todos"];
        if (todosNode is null)
        {
            snapshot = store.Read();
        }
        else
        {
            JsonArray? array;
            try
            {
                array = ParseTodos(todosNode);
            }
            catch (JsonException)
            {
                return Error("todo: todos must be a list of objects, got an unparseable string.");
            }

            if (array is null)
            {
                return Error("todo: todos must be a list.");
            }

            snapshot = store.Write(
                array.Select(ParseInput).ToArray(),
                GetBool(call.Arguments, "merge"));
        }

        var todos = ToJson(snapshot.Items);
        var payload = new JsonObject
        {
            ["todos"] = todos,
            ["revision"] = snapshot.Revision,
            ["summary"] = new JsonObject
            {
                ["total"] = snapshot.Items.Count,
                ["pending"] = snapshot.Items.Count(item => item.Status == "pending"),
                ["in_progress"] = snapshot.Items.Count(item => item.Status == "in_progress"),
                ["completed"] = snapshot.Items.Count(item => item.Status == "completed"),
                ["cancelled"] = snapshot.Items.Count(item => item.Status == "cancelled"),
            },
        };
        return new ToolResult(
            payload.ToJsonString(new JsonSerializerOptions { WriteIndented = false }),
            EventPayload: new JsonObject
            {
                ["todos"] = todos.DeepClone(),
                ["revision"] = snapshot.Revision,
            });
    }

    private async Task<TodoSnapshot?> LoadSnapshotAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (_sessions is null)
        {
            return null;
        }

        var message = await _sessions.GetLatestToolMessageAsync(
                sessionId,
                "todo",
                cancellationToken)
            .ConfigureAwait(false);
        if (message?.Content is not { Length: > 0 } content)
        {
            return null;
        }

        if (content.Length > MaxHydratedTodoResultCharacters)
        {
            throw new InvalidDataException("The persisted task snapshot exceeds the recovery limit.");
        }

        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("todos", out var todos)
            || todos.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The persisted task snapshot is malformed.");
        }

        var inputs = new List<TodoInput>();
        foreach (var item in todos.EnumerateArray())
        {
            inputs.Add(ParseInput(JsonNode.Parse(item.GetRawText())));
        }

        var revision = root.TryGetProperty("revision", out var revisionValue)
                       && revisionValue.TryGetInt64(out var persistedRevision)
            ? Math.Max(0, persistedRevision)
            : 1;
        var items = NormalizeItems(inputs);
        return new TodoSnapshot(items, revision);
    }

    private async ValueTask<string?> GetActiveForInjectionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        var store = _stores.GetOrAdd(sessionId, static _ => new TodoStore());
        await store.EnsureHydratedAsync(
                token => LoadSnapshotAsync(sessionId, token),
                cancellationToken)
            .ConfigureAwait(false);
        return store.FormatActiveForInjection();
    }

    private static JsonArray? ParseTodos(JsonNode node)
    {
        if (node is JsonArray array)
        {
            return array;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var serialized))
        {
            return JsonNode.Parse(serialized ?? string.Empty) as JsonArray;
        }

        return null;
    }

    private static TodoInput ParseInput(JsonNode? node)
    {
        if (node is not JsonObject item)
        {
            return new TodoInput(
                false, null,
                false, null,
                false, null,
                false, null,
                IsObject: false);
        }

        return new TodoInput(
            item.ContainsKey("id"),
            NodeText(item["id"]),
            item.ContainsKey("content"),
            NodeText(item["content"]),
            item.ContainsKey("status"),
            NodeText(item["status"]),
            item.ContainsKey("parent"),
            NodeText(item["parent"]),
            IsObject: true);
    }

    private static string? NodeText(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : node.ToJsonString();
    }

    private static JsonArray ToJson(IEnumerable<TodoItem> items)
    {
        var result = new JsonArray();
        foreach (var item in items)
        {
            var json = new JsonObject
            {
                ["id"] = item.Id,
                ["content"] = item.Content,
                ["status"] = item.Status,
            };
            if (!string.IsNullOrWhiteSpace(item.ParentId))
            {
                json["parent"] = item.ParentId;
            }

            result.Add(json);
        }

        return result;
    }

    private static ToolResult Error(string message) =>
        new(
            new JsonObject
            {
                ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
            }.ToJsonString(),
            IsError: true);

    private static bool GetBool(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value
        && value.TryGetValue<bool>(out var result)
        && result;

    private static string CapContent(string value)
    {
        if (value.Length <= MaxTodoContentCharacters)
        {
            return value;
        }

        return value[..(MaxTodoContentCharacters - TruncationMarker.Length)]
            + TruncationMarker;
    }

    private static TodoItem Validate(TodoInput input)
    {
        if (!input.IsObject)
        {
            return new TodoItem("?", "(invalid item)", "pending", null);
        }

        var id = input.Id?.Trim();
        var content = input.Content?.Trim();
        var status = input.Status?.Trim().ToLowerInvariant();
        var normalizedId = string.IsNullOrEmpty(id) ? "?" : id;
        var parent = input.ParentId?.Trim();
        return new TodoItem(
            normalizedId,
            string.IsNullOrEmpty(content) ? "(no description)" : CapContent(content),
            status is not null && ValidStatuses.Contains(status) ? status : "pending",
            string.IsNullOrEmpty(parent) || string.Equals(parent, normalizedId, StringComparison.Ordinal)
                ? null
                : parent);
    }

    private static IReadOnlyList<TodoInput> Dedupe(IReadOnlyList<TodoInput> inputs)
    {
        var last = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < inputs.Count; index++)
        {
            var input = inputs[index];
            var key = input.IsObject
                ? input.Id?.Trim() ?? "?"
                : $"__invalid_{index}";
            if (string.IsNullOrEmpty(key))
            {
                key = "?";
            }

            last[key] = index;
        }

        return last.Values
            .Order()
            .Select(index => inputs[index])
            .ToArray();
    }

    private static List<TodoItem> NormalizeItems(IReadOnlyList<TodoInput> inputs)
    {
        var normalized = Dedupe(inputs)
            .Select(Validate)
            .Take(MaxTodoItems)
            .ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = normalized
            .AsEnumerable()
            .Reverse()
            .Where(item => seen.Add(item.Id))
            .Reverse()
            .ToList();
        SanitizeParents(items);
        NormalizeOrder(items);
        return items;
    }

    private static void SanitizeParents(List<TodoItem> items)
    {
        var byId = items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (item.ParentId is { } parent && !byId.ContainsKey(parent))
            {
                item = item with { ParentId = null };
                items[index] = item;
                byId[item.Id] = item;
            }
        }

        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var seen = new HashSet<string>(StringComparer.Ordinal) { item.Id };
            var cursor = item;
            while (cursor.ParentId is { } parent)
            {
                if (!seen.Add(parent))
                {
                    item = item with { ParentId = null };
                    items[index] = item;
                    byId[item.Id] = item;
                    break;
                }

                cursor = byId[parent];
            }
        }
    }

    private static void NormalizeOrder(List<TodoItem> items)
    {
        if (items.Any(item => item.ParentId is not null))
        {
            return;
        }

        var activeIndex = items.FindIndex(item => item.Status == "in_progress");
        if (activeIndex <= 0)
        {
            return;
        }

        var firstPending = items.FindIndex(0, activeIndex, item => item.Status == "pending");
        if (firstPending < 0)
        {
            return;
        }

        var active = items[activeIndex];
        items.RemoveAt(activeIndex);
        items.Insert(firstPending, active);
    }

    private static JsonObject Schema() =>
        new()
        {
            ["name"] = "todo",
            ["description"] =
                "Manage the current session task list. Omit todos to read; merge=false replaces; merge=true updates by id. Break large phases into subtasks with parent. Every call returns the full ordered list.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["todos"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Task items to write. Omit to read.",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["id"] = new JsonObject { ["type"] = "string" },
                                ["content"] = new JsonObject { ["type"] = "string" },
                                ["status"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["enum"] = new JsonArray(
                                        "pending", "in_progress", "completed", "cancelled"),
                                },
                                ["parent"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["description"] = "Optional id of another task, making this a nested subtask.",
                                },
                            },
                            ["required"] = new JsonArray("id", "content", "status"),
                        },
                    },
                    ["merge"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["default"] = false,
                    },
                },
                ["required"] = new JsonArray(),
            },
        };

    private sealed class TodoStore
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _hydrationGate = new(1, 1);
        private List<TodoItem> _items = [];
        private long _revision;
        private bool _hydrated;

        public async Task EnsureHydratedAsync(
            Func<CancellationToken, Task<TodoSnapshot?>> loader,
            CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _hydrated))
            {
                return;
            }

            await _hydrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_hydrated)
                {
                    return;
                }

                var snapshot = await loader(cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    if (snapshot is not null)
                    {
                        _items = snapshot.Items.ToList();
                        _revision = Math.Max(0, snapshot.Revision);
                    }

                    Volatile.Write(ref _hydrated, true);
                }
            }
            finally
            {
                _hydrationGate.Release();
            }
        }

        public TodoSnapshot Read()
        {
            lock (_gate)
            {
                return new TodoSnapshot(_items.ToArray(), _revision);
            }
        }

        public TodoSnapshot Write(IReadOnlyList<TodoInput> inputs, bool merge)
        {
            lock (_gate)
            {
                var before = _items.ToArray();
                if (!merge)
                {
                    _items = NormalizeItems(inputs);
                }
                else
                {
                    var existing = new Dictionary<string, TodoItem>(StringComparer.Ordinal);
                    foreach (var item in _items)
                    {
                        existing[item.Id] = item;
                    }

                    foreach (var input in Dedupe(inputs))
                    {
                        var id = input.Id?.Trim();
                        if (string.IsNullOrEmpty(id))
                        {
                            continue;
                        }

                        if (existing.TryGetValue(id, out var current))
                        {
                            var content = current.Content;
                            var status = current.Status;
                            var parent = current.ParentId;
                            if (input.HasContent && !string.IsNullOrWhiteSpace(input.Content))
                            {
                                content = CapContent(input.Content.Trim());
                            }

                            if (input.HasStatus)
                            {
                                var candidate = input.Status?.Trim().ToLowerInvariant();
                                if (candidate is not null && ValidStatuses.Contains(candidate))
                                {
                                    status = candidate;
                                }
                            }

                            if (input.HasParent)
                            {
                                var candidate = input.ParentId?.Trim();
                                parent = string.IsNullOrEmpty(candidate)
                                         || string.Equals(candidate, id, StringComparison.Ordinal)
                                    ? null
                                    : candidate;
                            }

                            existing[id] = current with
                            {
                                Content = content,
                                Status = status,
                                ParentId = parent,
                            };
                        }
                        else
                        {
                            var added = Validate(input);
                            existing[added.Id] = added;
                            _items.Add(added);
                        }
                    }

                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    _items = _items
                        .Select(item => existing.GetValueOrDefault(item.Id, item))
                        .Where(item => seen.Add(item.Id))
                        .Take(MaxTodoItems)
                        .ToList();
                    SanitizeParents(_items);
                    NormalizeOrder(_items);
                }

                if (!before.SequenceEqual(_items))
                {
                    _revision++;
                }

                return new TodoSnapshot(_items.ToArray(), _revision);
            }
        }

        public string? FormatActiveForInjection()
        {
            lock (_gate)
            {
                var children = _items
                    .Where(item => item.ParentId is not null)
                    .GroupBy(item => item.ParentId!, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
                var roots = _items.Where(item => item.ParentId is null).ToArray();
                var lines = new List<string>
                {
                    "[Your active task list was preserved across context compression]",
                };

                bool Render(TodoItem item, int depth, List<string> output)
                {
                    var childLines = new List<string>();
                    var hasActiveChild = false;
                    if (children.TryGetValue(item.Id, out var nested))
                    {
                        foreach (var child in nested)
                        {
                            hasActiveChild |= Render(child, depth + 1, childLines);
                        }
                    }

                    var keep = item.Status is "pending" or "in_progress" || hasActiveChild;
                    if (keep)
                    {
                        var marker = item.Status switch
                        {
                            "in_progress" => "[>]",
                            "completed" => "[x]",
                            "cancelled" => "[-]",
                            _ => "[ ]",
                        };
                        output.Add($"{new string(' ', depth * 2)}- {marker} {item.Id}. {item.Content} ({item.Status})");
                        output.AddRange(childLines);
                    }

                    return keep;
                }

                foreach (var root in roots)
                {
                    Render(root, 0, lines);
                }

                return lines.Count == 1 ? null : string.Join('\n', lines);
            }
        }
    }

    private sealed record TodoInput(
        bool HasId,
        string? Id,
        bool HasContent,
        string? Content,
        bool HasStatus,
        string? Status,
        bool HasParent,
        string? ParentId,
        bool IsObject);

    private sealed record TodoSnapshot(IReadOnlyList<TodoItem> Items, long Revision);

    private sealed class TodoMemorySurface : IMemorySurface, IAsyncDisposable
    {
        private readonly IMemorySurface _inner;
        private readonly TodoToolService _owner;

        public TodoMemorySurface(IMemorySurface inner, TodoToolService owner)
        {
            _inner = inner;
            _owner = owner;
        }

        public int PreCompressCheckpointApiVersion => _inner.PreCompressCheckpointApiVersion;

        public ValueTask PrepareTurnAsync(
            string sessionId,
            string userMessage,
            CancellationToken cancellationToken = default)
            => _inner.PrepareTurnAsync(sessionId, userMessage, cancellationToken);

        public ValueTask<MemoryTurnSnapshot> GetContextAsync(
            string sessionId,
            CancellationToken cancellationToken = default)
            => _inner.GetContextAsync(sessionId, cancellationToken);

        public ValueTask OnTurnCompletedAsync(
            string sessionId,
            string userMessage,
            string? assistantMessage,
            CancellationToken cancellationToken = default)
            => _inner.OnTurnCompletedAsync(
                sessionId,
                userMessage,
                assistantMessage,
                cancellationToken);

        public ValueTask OnSessionReboundAsync(string previousSessionId, string sessionId,
            CancellationToken cancellationToken = default)
            => _inner.OnSessionReboundAsync(previousSessionId, sessionId, cancellationToken);

        public async ValueTask<string> OnPreCompressAsync(
            string sessionId,
            IReadOnlyList<JsonObject> messages,
            CancellationToken cancellationToken = default)
            => await OnPreCompressAsync(
                    MemoryPreCompressRequest.Create(sessionId, messages),
                    cancellationToken)
                .ConfigureAwait(false);

        public async ValueTask<string> OnPreCompressAsync(
            MemoryPreCompressRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var memory = await _inner.OnPreCompressAsync(request, cancellationToken)
                .ConfigureAwait(false);
            string? tasks;
            try
            {
                tasks = await _owner.GetActiveForInjectionAsync(
                        request.SessionId,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                tasks = null;
            }

            return string.IsNullOrWhiteSpace(tasks)
                ? memory
                : string.IsNullOrWhiteSpace(memory)
                    ? tasks
                    : memory.TrimEnd() + "\n\n" + tasks;
        }

        public ValueTask OnSessionEndAsync(
            string sessionId,
            IReadOnlyList<JsonObject> messages,
            CancellationToken cancellationToken = default)
            => _inner.OnSessionEndAsync(sessionId, messages, cancellationToken);

        public ValueTask DisposeAsync()
            => _inner is IAsyncDisposable disposable ? disposable.DisposeAsync() : ValueTask.CompletedTask;
    }
}

public sealed record TodoItem(string Id, string Content, string Status, string? ParentId = null);


using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Context;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Memory;
using LLATIA.Agent.State;

namespace LLATIA.Agent.Tools;

public sealed class SessionSearchToolService
{
    public const int DiscoveryScanLimit = 300;
    public const int DefaultDiscoveryLimit = 3;
    public const int DefaultWindow = 5;
    private const int DiscoveryBookendContentLimit = 1_200;
    private const int DiscoveryWindowContentLimit = 4_000;

    private static readonly HashSet<string> HiddenSources =
        new(["subagent", "tool"], StringComparer.Ordinal);

    private readonly SessionDb _currentDatabase;
    private readonly MemoryScopeResolver _resolver;
    private readonly string _personaId;
    private readonly Func<MemoryScope> _scope;

    public SessionSearchToolService(
        SessionDb currentDatabase,
        MemoryScopeResolver resolver,
        string personaId,
        Func<MemoryScope> scopeProvider)
    {
        _currentDatabase = currentDatabase ?? throw new ArgumentNullException(nameof(currentDatabase));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _personaId = MemoryScopeResolver.NormalizePersonaId(personaId);
        _scope = scopeProvider ?? throw new ArgumentNullException(nameof(scopeProvider));
    }

    public SessionSearchToolService(
        SessionDb currentDatabase,
        MemoryScopeResolver resolver,
        MemoryManager memory)
        : this(currentDatabase, resolver, memory?.PersonaId!, () => memory!.Scope)
    {
        ArgumentNullException.ThrowIfNull(memory);
    }

    public void Register(ToolRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Register(new ToolEntry(
            "session_search",
            "session_search",
            Schema(),
            HandleAsync,
            IsAsync: true,
            Emoji: "🔍",
            Parallelism: ToolParallelismKind.ParallelSafe));
    }

    private async ValueTask<ToolResult> HandleAsync(
        ToolCall call,
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        var query = GetString(call.Arguments, "query")?.Trim() ?? string.Empty;
        var sessionId = GetString(call.Arguments, "session_id")?.Trim();
        var profile = GetString(call.Arguments, "profile")?.Trim();
        if (!string.IsNullOrEmpty(sessionId))
        {
            sessionId = sessionId.StartsWith("@session:", StringComparison.Ordinal)
                ? sessionId[9..]
                : sessionId;
            var slash = sessionId.IndexOf('/');
            if (slash > 0 && slash < sessionId.Length - 1)
            {
                profile ??= sessionId[..slash];
                sessionId = sessionId[(slash + 1)..];
            }
        }

        var databases = await ResolveDatabasesAsync(profile, cancellationToken).ConfigureAwait(false);
        if (databases.Error is not null)
        {
            return Error(databases.Error);
        }

        try
        {
            var around = GetLong(call.Arguments, "around_message_id");
            JsonObject response;
            if (!string.IsNullOrEmpty(sessionId) && around is not null)
            {
                response = await ScrollAsync(
                    databases.Databases,
                    sessionId,
                    around.Value,
                    Clamp(GetInt(call.Arguments, "window") ?? DefaultWindow, 1, 20),
                    context.SessionId,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (!string.IsNullOrEmpty(sessionId))
            {
                response = await ReadAsync(
                    databases.Databases,
                    sessionId,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (query.Length == 0)
            {
                response = await BrowseAsync(
                    databases.Databases,
                    Clamp(GetInt(call.Arguments, "limit") ?? DefaultDiscoveryLimit, 1, 10),
                    context.SessionId,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                response = await DiscoverAsync(
                    databases.Databases,
                    query,
                    ParseRoles(GetString(call.Arguments, "role_filter")),
                    Clamp(GetInt(call.Arguments, "limit") ?? DefaultDiscoveryLimit, 1, 10),
                    GetString(call.Arguments, "sort"),
                    context.SessionId,
                    cancellationToken).ConfigureAwait(false);
            }

            var success = response["success"]?.GetValue<bool>() == true;
            return new ToolResult(
                response.ToJsonString(new JsonSerializerOptions { WriteIndented = false }),
                IsError: !success);
        }
        finally
        {
            foreach (var database in databases.Databases.Where(item => item.Owned))
            {
                await database.Database.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<DatabaseResolution> ResolveDatabasesAsync(
        string? requestedProfile,
        CancellationToken cancellationToken)
    {
        var mode = _scope();
        string? normalizedProfile = null;
        if (!string.IsNullOrWhiteSpace(requestedProfile))
        {
            try
            {
                normalizedProfile = MemoryScopeResolver.NormalizePersonaId(requestedProfile);
            }
            catch (ArgumentException exception)
            {
                return DatabaseResolution.Failed(exception.Message);
            }
        }

        if (mode == MemoryScope.Isolated)
        {
            if (normalizedProfile is not null
                && !string.Equals(normalizedProfile, _personaId, StringComparison.Ordinal))
            {
                return DatabaseResolution.Failed(
                    "Cross-persona session search is disabled while agent.memory_scope is isolated.");
            }

            return DatabaseResolution.Success([new ScopedDatabase(_currentDatabase, _personaId, false)]);
        }

        if (normalizedProfile is not null)
        {
            var path = _resolver.ResolveStateDb(normalizedProfile);
            if (PathsEqual(path, _currentDatabase.DatabasePath))
            {
                return DatabaseResolution.Success([new ScopedDatabase(_currentDatabase, normalizedProfile, false)]);
            }

            if (!File.Exists(path))
            {
                return DatabaseResolution.Failed($"profile '{normalizedProfile}' does not have a state.db");
            }

            try
            {
                var database = await SessionDb.OpenAsync(path, readOnly: true, cancellationToken)
                    .ConfigureAwait(false);
                return DatabaseResolution.Success([new ScopedDatabase(database, normalizedProfile, true)]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return DatabaseResolution.Failed($"profile '{normalizedProfile}' could not be opened read-only");
            }
        }

        var result = new List<ScopedDatabase>
        {
            new(_currentDatabase, _personaId, false),
        };
        foreach (var path in _resolver.EnumerateSharedProfileStateDbs())
        {
            if (PathsEqual(path, _currentDatabase.DatabasePath))
            {
                continue;
            }

            try
            {
                var database = await SessionDb.OpenAsync(path, readOnly: true, cancellationToken)
                    .ConfigureAwait(false);
                var directory = Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty;
                var persona = directory.StartsWith("llatia-", StringComparison.Ordinal)
                    ? directory[7..]
                    : directory;
                result.Add(new ScopedDatabase(database, persona, true));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
            }
        }

        return DatabaseResolution.Success(result);
    }

    private static async Task<JsonObject> DiscoverAsync(
        IReadOnlyList<ScopedDatabase> databases,
        string query,
        IReadOnlySet<string> roles,
        int limit,
        string? sort,
        string currentSessionId,
        CancellationToken cancellationToken)
    {
        var candidates = new List<SearchCandidate>();
        var ordinal = 0;
        foreach (var scoped in databases)
        {
            var hits = await scoped.Database.SearchMessagesAsync(
                query,
                DiscoveryScanLimit,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var hit in hits)
            {
                if (!roles.Contains(hit.Role) || HiddenSources.Contains(hit.Source))
                {
                    continue;
                }

                candidates.Add(new SearchCandidate(scoped, hit, ordinal++));
            }
        }

        candidates = candidates
            .OrderBy(candidate => candidate.Hit.Source == "cron" ? 1 : 0)
            .ThenBy(candidate => candidate.Ordinal)
            .ToList();
        var normalizedSort = sort?.Trim().ToLowerInvariant();
        if (normalizedSort == "newest")
        {
            candidates = candidates.OrderByDescending(candidate => candidate.Hit.SessionStartedAt).ToList();
        }
        else if (normalizedSort == "oldest")
        {
            candidates = candidates.OrderBy(candidate => candidate.Hit.SessionStartedAt).ToList();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new JsonArray();
        var currentLineages = new Dictionary<SessionDb, string>();
        var compressionEndedBySession = new Dictionary<SessionDb, Dictionary<string, bool>>();
        foreach (var candidate in candidates)
        {
            var lineageRoot = await ResolveRootAsync(
                candidate.Scope.Database,
                candidate.Hit.SessionId,
                cancellationToken).ConfigureAwait(false);
            if (!currentLineages.TryGetValue(candidate.Scope.Database, out var currentLineage))
            {
                currentLineage = await ResolveRootAsync(
                    candidate.Scope.Database,
                    currentSessionId,
                    cancellationToken).ConfigureAwait(false);
                currentLineages[candidate.Scope.Database] = currentLineage;
            }

            var compactedHit = candidate.Hit.Active == 0 && candidate.Hit.Compacted != 0;
            if (!compressionEndedBySession.TryGetValue(candidate.Scope.Database, out var endedCache))
            {
                endedCache = new Dictionary<string, bool>(StringComparer.Ordinal);
                compressionEndedBySession[candidate.Scope.Database] = endedCache;
            }

            if (!endedCache.TryGetValue(candidate.Hit.SessionId, out var compressionEnded))
            {
                compressionEnded = await IsCompressionEndedAsync(
                    candidate.Scope.Database,
                    candidate.Hit.SessionId,
                    cancellationToken).ConfigureAwait(false);
                endedCache[candidate.Hit.SessionId] = compressionEnded;
            }

            var sameLineage = currentLineage.Length > 0
                              && string.Equals(
                                  lineageRoot,
                                  currentLineage,
                                  StringComparison.Ordinal);
            if (sameLineage
                && !(compressionEnded || compactedHit))
            {
                continue;
            }

            if (string.Equals(candidate.Hit.SessionId, currentSessionId, StringComparison.Ordinal)
                && !compactedHit)
            {
                continue;
            }

            var lineageKey = candidate.Scope.Persona + "\0" + lineageRoot;
            if (!seen.Add(lineageKey))
            {
                continue;
            }

            var session = await candidate.Scope.Database.GetSessionAsync(lineageRoot, cancellationToken)
                .ConfigureAwait(false)
                ?? await candidate.Scope.Database.GetSessionAsync(
                    candidate.Hit.SessionId,
                    cancellationToken).ConfigureAwait(false);
            var view = await AnchoredViewAsync(
                candidate.Scope.Database,
                candidate.Hit.SessionId,
                candidate.Hit.Id,
                DefaultWindow,
                3,
                cancellationToken).ConfigureAwait(false);
            var entry = new JsonObject
            {
                ["session_id"] = candidate.Hit.SessionId,
                ["profile"] = candidate.Scope.Persona,
                ["when"] = FormatTimestamp(session?.StartedAt ?? candidate.Hit.SessionStartedAt),
                ["source"] = session?.Source ?? candidate.Hit.Source,
                ["model"] = session?.Model ?? candidate.Hit.Model ?? "unknown",
                ["title"] = session?.Title,
                ["matched_role"] = candidate.Hit.Role,
                ["match_message_id"] = candidate.Hit.Id,
                ["snippet"] = candidate.Hit.Snippet ?? string.Empty,
                ["bookend_start"] = ShapeMessages(
                    view.BookendStart.Where(message => !IsCompactionSummary(message)),
                    maxContentCharacters: DiscoveryBookendContentLimit),
                ["messages"] = ShapeMessages(
                    view.Window,
                    candidate.Hit.Id,
                    DiscoveryWindowContentLimit),
                ["bookend_end"] = ShapeMessages(
                    view.BookendEnd.Where(message => !IsCompactionSummary(message)),
                    maxContentCharacters: DiscoveryBookendContentLimit),
                ["messages_before"] = view.MessagesBefore,
                ["messages_after"] = view.MessagesAfter,
            };
            if (!string.Equals(lineageRoot, candidate.Hit.SessionId, StringComparison.Ordinal))
            {
                entry["parent_session_id"] = lineageRoot;
            }

            results.Add(entry);
            if (results.Count >= limit)
            {
                break;
            }
        }

        return new JsonObject
        {
            ["success"] = true,
            ["mode"] = "discover",
            ["query"] = query,
            ["results"] = results,
            ["count"] = results.Count,
            ["sessions_searched"] = seen.Count,
            ["message"] = results.Count == 0 ? "No matching sessions found." : null,
        };
    }

    private static async Task<JsonObject> ScrollAsync(
        IReadOnlyList<ScopedDatabase> databases,
        string sessionId,
        long anchorId,
        int window,
        string currentSessionId,
        CancellationToken cancellationToken)
    {
        foreach (var scoped in databases)
        {
            var session = await scoped.Database.GetSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (session is null)
            {
                continue;
            }

            var requestedRoot = await ResolveRootAsync(scoped.Database, sessionId, cancellationToken)
                .ConfigureAwait(false);
            var currentRoot = await ResolveRootAsync(
                scoped.Database,
                currentSessionId,
                cancellationToken).ConfigureAwait(false);
            if (currentRoot.Length > 0 && string.Equals(requestedRoot, currentRoot, StringComparison.Ordinal))
            {
                return Failure(
                    "scroll rejected: anchor lives in the current session lineage "
                    + "(already in your active context)");
            }

            var view = await AnchoredViewAsync(
                scoped.Database,
                sessionId,
                anchorId,
                window,
                0,
                cancellationToken).ConfigureAwait(false);
            if (view.Window.Count == 0)
            {
                return Failure($"around_message_id {anchorId} not in session_id {sessionId}");
            }

            return new JsonObject
            {
                ["success"] = true,
                ["mode"] = "scroll",
                ["session_id"] = sessionId,
                ["profile"] = scoped.Persona,
                ["around_message_id"] = anchorId,
                ["session_meta"] = SessionMeta(session),
                ["window"] = window,
                ["messages"] = ShapeMessages(view.Window, anchorId),
                ["messages_before"] = view.MessagesBefore,
                ["messages_after"] = view.MessagesAfter,
            };
        }

        return Failure($"session_id not found: {sessionId}");
    }

    private static async Task<JsonObject> ReadAsync(
        IReadOnlyList<ScopedDatabase> databases,
        string sessionId,
        CancellationToken cancellationToken)
    {
        foreach (var scoped in databases)
        {
            var session = await scoped.Database.GetSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (session is null)
            {
                continue;
            }

            var messages = await GetVisibleMessagesAsync(scoped.Database, sessionId, cancellationToken)
                .ConfigureAwait(false);
            var truncated = messages.Count > 30;
            var selected = truncated
                ? messages.Take(20).Concat(messages.TakeLast(10)).ToArray()
                : messages.ToArray();
            return new JsonObject
            {
                ["success"] = true,
                ["mode"] = "read",
                ["session_id"] = sessionId,
                ["profile"] = scoped.Persona,
                ["session_meta"] = SessionMeta(session),
                ["message_count"] = messages.Count,
                ["truncated"] = truncated,
                ["messages"] = ShapeMessages(selected),
                ["message"] = truncated
                    ? $"Session has {messages.Count} messages; showing first 20 + last 10."
                    : null,
            };
        }

        return Failure($"session_id not found: {sessionId}");
    }

    private static async Task<JsonObject> BrowseAsync(
        IReadOnlyList<ScopedDatabase> databases,
        int limit,
        string currentSessionId,
        CancellationToken cancellationToken)
    {
        var candidates = new List<(ScopedDatabase Scope, SessionRecord Session, double LastActive, string Preview)>();
        foreach (var scoped in databases)
        {
            var sessions = await scoped.Database.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var session in sessions)
            {
                if (HiddenSources.Contains(session.Source)
                    || !string.IsNullOrEmpty(session.ParentSessionId)
                    || session.Archived != 0
                    || string.Equals(session.Id, currentSessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                var messages = await GetVisibleMessagesAsync(scoped.Database, session.Id, cancellationToken)
                    .ConfigureAwait(false);
                var last = messages.LastOrDefault();
                candidates.Add((
                    scoped,
                    session,
                    last?.Timestamp ?? session.StartedAt,
                    Clip(last?.Content, 240)));
            }
        }

        var results = new JsonArray();
        foreach (var item in candidates
                     .OrderByDescending(item => item.LastActive)
                     .Take(limit))
        {
            results.Add(new JsonObject
            {
                ["session_id"] = item.Session.Id,
                ["profile"] = item.Scope.Persona,
                ["title"] = item.Session.Title,
                ["source"] = item.Session.Source,
                ["started_at"] = item.Session.StartedAt,
                ["last_active"] = item.LastActive,
                ["message_count"] = item.Session.MessageCount ?? 0,
                ["preview"] = item.Preview,
            });
        }

        return new JsonObject
        {
            ["success"] = true,
            ["mode"] = "browse",
            ["results"] = results,
            ["count"] = results.Count,
            ["message"] = $"Showing {results.Count} most recent sessions.",
        };
    }

    private static async Task<AnchoredView> AnchoredViewAsync(
        SessionDb database,
        string sessionId,
        long anchorId,
        int window,
        int bookend,
        CancellationToken cancellationToken)
    {
        var messages = await GetVisibleMessagesAsync(database, sessionId, cancellationToken)
            .ConfigureAwait(false);
        var index = messages.FindIndex(message => message.Id == anchorId);
        if (index < 0)
        {
            return AnchoredView.Empty;
        }

        var start = Math.Max(0, index - window);
        var count = Math.Min(messages.Count - start, (window * 2) + 1);
        var conversational = messages
            .Where(message => message.Role is "user" or "assistant")
            .ToArray();
        return new AnchoredView(
            messages.GetRange(start, count),
            bookend == 0 ? [] : conversational.Take(bookend).ToArray(),
            bookend == 0 ? [] : conversational.TakeLast(bookend).ToArray(),
            index,
            messages.Count - index - 1);
    }

    private static async Task<List<MessageRecord>> GetVisibleMessagesAsync(
        SessionDb database,
        string sessionId,
        CancellationToken cancellationToken)
        => (await database.GetMessagesAsync(
                sessionId,
                includeInactive: true,
                cancellationToken: cancellationToken).ConfigureAwait(false))
            .Where(message => message.Active == 1 || message.Compacted == 1)
            .Where(message => !message.IsInternal)
            .ToList();

    private static async Task<string> ResolveRootAsync(
        SessionDb database,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return string.Empty;
        }

        var current = sessionId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (seen.Add(current))
        {
            var session = await database.GetSessionAsync(current, cancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                break;
            }

            if (string.IsNullOrEmpty(session.ParentSessionId))
            {
                break;
            }

            current = session.ParentSessionId;
        }

        return current;
    }

    private static bool IsCompactionSummary(MessageRecord message)
    {
        if (ContextMetadata.IsCompressedSummary(message.CodexMessageItems))
        {
            return true;
        }

        var content = message.Content?.TrimStart();
        return content?.StartsWith("[CONTEXT COMPACTION", StringComparison.Ordinal) == true
               || content?.StartsWith("[CONTEXT SUMMARY]:", StringComparison.Ordinal) == true;
    }

    private static async Task<bool> IsCompressionEndedAsync(
        SessionDb database,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        var session = await database.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return string.Equals(session?.EndReason, "compression", StringComparison.Ordinal);
    }

    private static JsonArray ShapeMessages(
        IEnumerable<MessageRecord> messages,
        long? anchorId = null,
        int? maxContentCharacters = null)
    {
        var result = new JsonArray();
        foreach (var message in messages)
        {
            var originalContent = message.Content;
            var contentTruncated = maxContentCharacters is > 0
                                   && originalContent is { Length: > 0 }
                                   && originalContent.Length > maxContentCharacters.Value;
            var item = new JsonObject
            {
                ["id"] = message.Id,
                ["role"] = message.Role,
                ["content"] = contentTruncated
                    ? originalContent![..maxContentCharacters!.Value] + "…"
                    : originalContent,
                ["timestamp"] = message.Timestamp,
            };
            if (!string.IsNullOrEmpty(message.ToolName))
            {
                item["tool_name"] = message.ToolName;
            }

            if (!string.IsNullOrEmpty(message.ToolCalls))
            {
                item["tool_calls"] = ParseJsonOrString(message.ToolCalls);
            }

            if (!string.IsNullOrEmpty(message.ToolCallId))
            {
                item["tool_call_id"] = message.ToolCallId;
            }

            if (anchorId == message.Id)
            {
                item["anchor"] = true;
            }

            if (contentTruncated)
            {
                item["content_truncated"] = true;
                item["original_content_chars"] = originalContent!.Length;
            }

            result.Add(item);
        }

        return result;
    }

    private static JsonObject SessionMeta(SessionRecord session)
        => new()
        {
            ["when"] = FormatTimestamp(session.StartedAt),
            ["source"] = session.Source,
            ["model"] = session.Model,
            ["title"] = session.Title,
        };

    private static JsonNode ParseJsonOrString(string value)
    {
        try
        {
            return JsonNode.Parse(value) ?? JsonValue.Create(value)!;
        }
        catch (JsonException)
        {
            return JsonValue.Create(value)!;
        }
    }

    private static IReadOnlySet<string> ParseRoles(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new HashSet<string>(["user", "assistant"], StringComparer.Ordinal);
        }

        return new HashSet<string>(
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.Ordinal);
    }

    private static string FormatTimestamp(double value)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(value * 1000))
                .ToString("MMMM dd, yyyy 'at' hh:mm tt", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string Clip(string? value, int limit)
    {
        value ??= string.Empty;
        return value.Length <= limit ? value : value[..limit] + "…";
    }

    private static JsonObject Failure(string message)
        => new()
        {
            ["success"] = false,
            ["error"] = LLATIA.Trust.SecretRedactor.Redact(message),
        };

    private static ToolResult Error(string message)
        => new(Failure(message).ToJsonString(), IsError: true);

    private static int Clamp(int value, int minimum, int maximum)
        => Math.Max(minimum, Math.Min(maximum, value));

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? GetString(JsonObject value, string key)
        => value[key] is JsonValue node && node.TryGetValue<string>(out var text) ? text : null;

    private static int? GetInt(JsonObject value, string key)
    {
        var number = GetLong(value, key);
        return number is >= int.MinValue and <= int.MaxValue ? (int)number.Value : null;
    }

    private static long? GetLong(JsonObject value, string key)
    {
        if (value[key] is not JsonValue node)
        {
            return null;
        }

        if (node.TryGetValue<long>(out var number))
        {
            return number;
        }

        if (node.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        return node.TryGetValue<string>(out var text)
               && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    private static JsonObject Schema()
        => new()
        {
            ["name"] = "session_search",
            ["description"] =
                "FTS5 search and anchored scrolling over actual local session messages. "
                + "Pass query for discovery, session_id+around_message_id for scroll, "
                + "session_id alone for a bounded read, or no arguments to browse. "
                + "Cross-persona access follows agent.memory_scope.",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject { ["type"] = "string" },
                    ["limit"] = new JsonObject { ["type"] = "integer", ["default"] = 3 },
                    ["sort"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("newest", "oldest"),
                    },
                    ["session_id"] = new JsonObject { ["type"] = "string" },
                    ["around_message_id"] = new JsonObject { ["type"] = "integer" },
                    ["window"] = new JsonObject { ["type"] = "integer", ["default"] = 5 },
                    ["role_filter"] = new JsonObject { ["type"] = "string" },
                    ["profile"] = new JsonObject { ["type"] = "string" },
                },
                ["required"] = new JsonArray(),
            },
        };

    private sealed record ScopedDatabase(SessionDb Database, string Persona, bool Owned);

    private sealed record SearchCandidate(ScopedDatabase Scope, MessageSearchHit Hit, int Ordinal);

    private sealed record AnchoredView(
        IReadOnlyList<MessageRecord> Window,
        IReadOnlyList<MessageRecord> BookendStart,
        IReadOnlyList<MessageRecord> BookendEnd,
        int MessagesBefore,
        int MessagesAfter)
    {
        public static AnchoredView Empty { get; } = new([], [], [], 0, 0);
    }

    private sealed record DatabaseResolution(
        IReadOnlyList<ScopedDatabase> Databases,
        string? Error)
    {
        public static DatabaseResolution Success(IReadOnlyList<ScopedDatabase> databases)
            => new(databases, null);

        public static DatabaseResolution Failed(string error) => new([], error);
    }
}

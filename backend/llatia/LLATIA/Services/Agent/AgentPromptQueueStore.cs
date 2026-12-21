using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LLATIA.Agent.Recovery;

namespace LLATIA.Services.Agent;

public sealed record QueuedPromptAttachment(
    string Name,
    string Path,
    bool IsImage,
    string? DataBase64 = null);

public sealed record QueuedPromptEntry(
    string Id,
    string SessionId,
    string Text,
    IReadOnlyList<QueuedPromptAttachment> Attachments,
    DateTimeOffset QueuedAt,
    int AutoAttemptCount = 0)
{
    [JsonIgnore]
    public int AttachmentCount => Attachments.Count;

    [JsonIgnore]
    public string Preview => !string.IsNullOrWhiteSpace(Text)
        ? Text.Trim().ReplaceLineEndings(" ")
        : AttachmentCount > 0
            ? $"{AttachmentCount} attachment(s)"
            : "Empty prompt";
}

public sealed record AgentPromptQueueChangedEventArgs(
    long Version,
    IReadOnlyList<string> SessionIds);

public interface IAgentPromptQueueStore
{
    event EventHandler<AgentPromptQueueChangedEventArgs>? Changed;

    long Version { get; }

    IReadOnlyList<QueuedPromptEntry> Get(string sessionId);

    IReadOnlyDictionary<string, IReadOnlyList<QueuedPromptEntry>> Snapshot();

    QueuedPromptEntry Enqueue(
        string sessionId,
        string text,
        IReadOnlyList<QueuedPromptAttachment>? attachments = null);

    bool Update(
        string sessionId,
        string entryId,
        string text,
        IReadOnlyList<QueuedPromptAttachment>? attachments = null);

    bool Remove(string sessionId, string entryId);

    bool Promote(string sessionId, string entryId);

    bool ResetAutoAttempts(string sessionId, string entryId);

    int RecordAutoAttempt(string sessionId, string entryId);

    bool Migrate(string fromSessionId, string toSessionId);
}

public sealed class JsonAgentPromptQueueStore : IAgentPromptQueueStore
{
    private const int SchemaVersion = 1;
    private const long MaximumQueueFileBytes = 256L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly object _sync = new();
    private readonly string _path;
    private readonly bool _persist;
    private readonly IOperationLedger? _operationLedger;
    private string? _loadErrorCode;
    private QueueDocument _document;
    private long _version;

    public JsonAgentPromptQueueStore(string? path = null, IOperationLedger? operationLedger = null)
    {
        _persist = true;
        _path = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(
                BackendStoragePaths.ApplicationDirectory,
                "workspace-prompt-queue.json")
            : Path.GetFullPath(path);
        _operationLedger = operationLedger;
        _document = LoadDocument();
    }

    internal JsonAgentPromptQueueStore(bool inMemory)
    {
        if (!inMemory)
        {
            throw new ArgumentException("Use the path constructor for persistent stores.", nameof(inMemory));
        }

        _persist = false;
        _path = string.Empty;
        _document = new QueueDocument();
    }

    public event EventHandler<AgentPromptQueueChangedEventArgs>? Changed;

    public string FilePath => _path;

    public bool IsHealthy => _loadErrorCode is null;

    public string HealthCode => _loadErrorCode ?? "healthy";

    public long Version
    {
        get
        {
            lock (_sync)
            {
                return _version;
            }
        }
    }

    public IReadOnlyList<QueuedPromptEntry> Get(string sessionId)
    {
        sessionId = NormalizeToken(sessionId, nameof(sessionId));
        lock (_sync)
        {
            return _document.Queues.TryGetValue(sessionId, out var queue)
                ? CloneEntries(queue)
                : [];
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<QueuedPromptEntry>> Snapshot()
    {
        lock (_sync)
        {
            return _document.Queues.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<QueuedPromptEntry>)CloneEntries(pair.Value),
                StringComparer.Ordinal);
        }
    }

    public QueuedPromptEntry Enqueue(
        string sessionId,
        string text,
        IReadOnlyList<QueuedPromptAttachment>? attachments = null)
    {
        sessionId = NormalizeToken(sessionId, nameof(sessionId));
        var entry = new QueuedPromptEntry(
            $"queued-{Guid.NewGuid():N}",
            sessionId,
            text ?? string.Empty,
            CloneAttachments(attachments ?? []),
            DateTimeOffset.UtcNow);
        if (string.IsNullOrWhiteSpace(entry.Text) && entry.Attachments.Count == 0)
        {
            throw new ArgumentException("A queued prompt requires text or an attachment.", nameof(text));
        }

        Mutate([sessionId], document =>
        {
            var queue = GetOrCreateQueue(document, sessionId);
            queue.Add(entry);
            return true;
        });
        return CloneEntry(entry);
    }

    public bool Update(
        string sessionId,
        string entryId,
        string text,
        IReadOnlyList<QueuedPromptAttachment>? attachments = null)
    {
        sessionId = NormalizeToken(sessionId, nameof(sessionId));
        entryId = NormalizeToken(entryId, nameof(entryId));
        return Mutate([sessionId], document =>
        {
            if (!document.Queues.TryGetValue(sessionId, out var queue))
            {
                return false;
            }

            var index = queue.FindIndex(entry => string.Equals(entry.Id, entryId, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            var current = queue[index];
            var nextAttachments = attachments is null
                ? current.Attachments
                : CloneAttachments(attachments);
            if (string.IsNullOrWhiteSpace(text) && nextAttachments.Count == 0)
            {
                return false;
            }

            queue[index] = current with
            {
                Text = text ?? string.Empty,
                Attachments = nextAttachments,
            };
            return true;
        });
    }

    public bool Remove(string sessionId, string entryId)
    {
        sessionId = NormalizeToken(sessionId, nameof(sessionId));
        entryId = NormalizeToken(entryId, nameof(entryId));
        return Mutate([sessionId], document =>
        {
            if (!document.Queues.TryGetValue(sessionId, out var queue))
            {
                return false;
            }

            var removed = queue.RemoveAll(entry => string.Equals(entry.Id, entryId, StringComparison.Ordinal)) > 0;
            if (queue.Count == 0)
            {
                document.Queues.Remove(sessionId);
            }

            return removed;
        });
    }

    public bool Promote(string sessionId, string entryId)
    {
        sessionId = NormalizeToken(sessionId, nameof(sessionId));
        entryId = NormalizeToken(entryId, nameof(entryId));
        return Mutate([sessionId], document =>
        {
            if (!document.Queues.TryGetValue(sessionId, out var queue))
            {
                return false;
            }

            var index = queue.FindIndex(entry => string.Equals(entry.Id, entryId, StringComparison.Ordinal));
            if (index <= 0)
            {
                return false;
            }

            var entry = queue[index];
            queue.RemoveAt(index);
            queue.Insert(0, entry);
            return true;
        });
    }

    public bool ResetAutoAttempts(string sessionId, string entryId)
        => SetAutoAttempts(sessionId, entryId, _ => 0) >= 0;

    public int RecordAutoAttempt(string sessionId, string entryId)
        => SetAutoAttempts(sessionId, entryId, current => checked(current + 1));

    public bool Migrate(string fromSessionId, string toSessionId)
    {
        fromSessionId = NormalizeToken(fromSessionId, nameof(fromSessionId));
        toSessionId = NormalizeToken(toSessionId, nameof(toSessionId));
        if (string.Equals(fromSessionId, toSessionId, StringComparison.Ordinal))
        {
            return false;
        }

        return Mutate([fromSessionId, toSessionId], document =>
        {
            if (!document.Queues.Remove(fromSessionId, out var source) || source.Count == 0)
            {
                return false;
            }

            var target = GetOrCreateQueue(document, toSessionId);
            target.AddRange(source.Select(entry => entry with { SessionId = toSessionId }));
            return true;
        });
    }

    private int SetAutoAttempts(
        string sessionId,
        string entryId,
        Func<int, int> update)
    {
        sessionId = NormalizeToken(sessionId, nameof(sessionId));
        entryId = NormalizeToken(entryId, nameof(entryId));
        var result = -1;
        Mutate([sessionId], document =>
        {
            if (!document.Queues.TryGetValue(sessionId, out var queue))
            {
                return false;
            }

            var index = queue.FindIndex(entry => string.Equals(entry.Id, entryId, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            result = Math.Max(0, update(queue[index].AutoAttemptCount));
            queue[index] = queue[index] with { AutoAttemptCount = result };
            return true;
        });
        return result;
    }

    private bool Mutate(
        IReadOnlyList<string> sessionIds,
        Func<QueueDocument, bool> mutation)
    {
        AgentPromptQueueChangedEventArgs? changed = null;
        OperationRecord? operation = null;
        var persistenceStarted = false;
        try
        {
            EnsureHealthy();
            if (_operationLedger is not null && _persist)
            {
                operation = _operationLedger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "prompt-queue",
                    IdempotencyKey = "prompt-queue:" + Guid.NewGuid().ToString("N"),
                    SessionId = sessionIds.FirstOrDefault(),
                    RetryPolicy = OperationRetryPolicy.PreparedOnly,
                    SafetyRequirements = OperationSafetyRequirement.Permission,
                }).GetAwaiter().GetResult();
            }

            lock (_sync)
            {
                var next = CloneDocument(_document);
                if (!mutation(next))
                {
                    if (_operationLedger is not null && operation is not null)
                    {
                        _ = _operationLedger.FailAsync(
                                operation.Id,
                                "prompt-no-change",
                                definitelyNotStarted: true)
                            .GetAwaiter().GetResult();
                    }
                    return false;
                }

                Normalize(next);
                if (_operationLedger is not null && operation is not null)
                {
                    operation = _operationLedger.MarkStartedAsync(operation.Id)
                        .GetAwaiter().GetResult();
                }
                persistenceStarted = true;
                RecoveryFaultInjector.Hit(RecoveryFaultInjector.PromptBeforeReplace);
                SaveDocument(next);
                RecoveryFaultInjector.Hit(RecoveryFaultInjector.PromptAfterReplace);
                if (_operationLedger is not null && operation is not null)
                {
                    operation = _operationLedger.MarkSideEffectCommittedAsync(
                            operation.Id,
                            "prompt-queue-replaced")
                        .GetAwaiter().GetResult();
                    _ = _operationLedger.CompleteAsync(operation.Id, "prompt-queue-finalized")
                        .GetAwaiter().GetResult();
                }
                _document = next;
                changed = new AgentPromptQueueChangedEventArgs(
                    ++_version,
                    sessionIds.Distinct(StringComparer.Ordinal).ToArray());
            }
        }
        catch (Exception exception)
        {
            if (_operationLedger is not null && operation is not null)
            {
                try
                {
                    _ = _operationLedger.FailAsync(
                            operation.Id,
                            "prompt-queue-" + exception.GetType().Name,
                            definitelyNotStarted: !persistenceStarted)
                        .GetAwaiter().GetResult();
                }
                catch { }
            }
            throw;
        }

        Changed?.Invoke(this, changed);
        return true;
    }

    private QueueDocument LoadDocument()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists)
            {
                return new QueueDocument();
            }
            if (info.Length <= 0)
            {
                _loadErrorCode = "queue-file-empty";
                return new QueueDocument();
            }
            if (info.Length > MaximumQueueFileBytes)
            {
                _loadErrorCode = "queue-file-too-large";
                return new QueueDocument();
            }

            var document = JsonSerializer.Deserialize<QueueDocument>(
                File.ReadAllText(_path, Utf8),
                JsonOptions);
            if (document is null)
            {
                _loadErrorCode = "queue-document-null";
                return new QueueDocument();
            }
            if (document.Version > SchemaVersion)
            {
                _loadErrorCode = "queue-schema-newer";
                return new QueueDocument();
            }
            return Normalize(document);
        }
        catch (Exception exception)
        {
            _loadErrorCode = "queue-load-" + exception.GetType().Name;
            return new QueueDocument();
        }
    }

    private void EnsureHealthy()
    {
        if (_loadErrorCode is not null)
        {
            throw new InvalidDataException(
                $"The prompt queue requires manual recovery ({_loadErrorCode}); its original file was not overwritten.");
        }
    }

    private void SaveDocument(QueueDocument document)
    {
        if (!_persist)
        {
            return;
        }

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = _path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = Utf8.GetBytes(JsonSerializer.Serialize(document, JsonOptions));
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       64 * 1024,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch
            {
            }
        }
    }

    private static QueueDocument Normalize(QueueDocument document)
    {
        document.Version = SchemaVersion;
        document.Queues ??= new Dictionary<string, List<QueuedPromptEntry>>(StringComparer.Ordinal);
        var normalized = new Dictionary<string, List<QueuedPromptEntry>>(StringComparer.Ordinal);
        foreach (var pair in document.Queues)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
            {
                continue;
            }

            var queue = pair.Value
                .Where(entry => entry is not null
                                && !string.IsNullOrWhiteSpace(entry.Id)
                                && (!string.IsNullOrWhiteSpace(entry.Text)
                                    || (entry.Attachments?.Count ?? 0) > 0))
                .Select(entry => entry with
                {
                    SessionId = pair.Key,
                    Text = entry.Text ?? string.Empty,
                    Attachments = CloneAttachments(entry.Attachments ?? []),
                    AutoAttemptCount = Math.Max(0, entry.AutoAttemptCount),
                })
                .ToList();
            if (queue.Count > 0)
            {
                normalized[pair.Key] = queue;
            }
        }

        document.Queues = normalized;
        return document;
    }

    private static QueueDocument CloneDocument(QueueDocument source)
        => new()
        {
            Version = source.Version,
            Queues = source.Queues.ToDictionary(
                pair => pair.Key,
                pair => CloneEntries(pair.Value).ToList(),
                StringComparer.Ordinal),
        };

    private static List<QueuedPromptEntry> GetOrCreateQueue(
        QueueDocument document,
        string sessionId)
    {
        if (!document.Queues.TryGetValue(sessionId, out var queue))
        {
            queue = [];
            document.Queues.Add(sessionId, queue);
        }

        return queue;
    }

    private static QueuedPromptEntry[] CloneEntries(IEnumerable<QueuedPromptEntry> entries)
        => entries.Select(CloneEntry).ToArray();

    private static QueuedPromptEntry CloneEntry(QueuedPromptEntry entry)
        => entry with { Attachments = CloneAttachments(entry.Attachments) };

    private static IReadOnlyList<QueuedPromptAttachment> CloneAttachments(
        IEnumerable<QueuedPromptAttachment> attachments)
        => attachments
            .Where(attachment => attachment is not null)
            .Select(attachment => attachment with { })
            .ToArray();

    private static string NormalizeToken(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty identifier is required.", parameterName);
        }

        return value.Trim();
    }

    private sealed class QueueDocument
    {
        public int Version { get; set; } = SchemaVersion;

        public Dictionary<string, List<QueuedPromptEntry>> Queues { get; set; } =
            new(StringComparer.Ordinal);
    }
}

public sealed class MemoryAgentPromptQueueStore : IAgentPromptQueueStore
{
    private readonly JsonAgentPromptQueueStore _inner;

    public MemoryAgentPromptQueueStore()
    {
        _inner = new JsonAgentPromptQueueStore(inMemory: true);
        _inner.Changed += (sender, args) => Changed?.Invoke(sender, args);
    }

    public event EventHandler<AgentPromptQueueChangedEventArgs>? Changed;

    public long Version => _inner.Version;

    public IReadOnlyList<QueuedPromptEntry> Get(string sessionId) => _inner.Get(sessionId);

    public IReadOnlyDictionary<string, IReadOnlyList<QueuedPromptEntry>> Snapshot() => _inner.Snapshot();

    public QueuedPromptEntry Enqueue(string sessionId, string text, IReadOnlyList<QueuedPromptAttachment>? attachments = null)
        => _inner.Enqueue(sessionId, text, attachments);

    public bool Update(string sessionId, string entryId, string text, IReadOnlyList<QueuedPromptAttachment>? attachments = null)
        => _inner.Update(sessionId, entryId, text, attachments);

    public bool Remove(string sessionId, string entryId) => _inner.Remove(sessionId, entryId);

    public bool Promote(string sessionId, string entryId) => _inner.Promote(sessionId, entryId);

    public bool ResetAutoAttempts(string sessionId, string entryId) => _inner.ResetAutoAttempts(sessionId, entryId);

    public int RecordAutoAttempt(string sessionId, string entryId) => _inner.RecordAutoAttempt(sessionId, entryId);

    public bool Migrate(string fromSessionId, string toSessionId) => _inner.Migrate(fromSessionId, toSessionId);
}


using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LLATIA.Agent.Config;
using LLATIA.Agent.Security;
using SharedTrust = LLATIA.Trust;

namespace LLATIA.Agent.Memory;

public enum MemoryTarget
{
    Memory,
    User,
}

public enum MemoryNotificationLevel
{
    Off,
    On,
    Verbose,
}

public sealed record MemoryOptions
{
    public const int DefaultMemoryCharacterLimit = 2_200;
    public const int DefaultUserCharacterLimit = 1_375;
    public const int DefaultNudgeInterval = 10;

    public MemoryScope Scope { get; init; } = MemoryScope.Isolated;

    public bool Enabled { get; init; } = true;

    public bool UserProfileEnabled { get; init; } = true;

    public int MemoryCharacterLimit { get; init; } = DefaultMemoryCharacterLimit;

    public int UserCharacterLimit { get; init; } = DefaultUserCharacterLimit;

    public bool WriteApprovalEnabled { get; init; }

    public int NudgeInterval { get; init; } = DefaultNudgeInterval;

    public MemoryNotificationLevel NotificationLevel { get; init; } = MemoryNotificationLevel.On;

    public static MemoryOptions FromConfiguration(AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new MemoryOptions
        {
            Enabled = Boolean(configuration.Resolve("memory.memory_enabled"), fallback: true),
            UserProfileEnabled = Boolean(
                configuration.Resolve("memory.user_profile_enabled"),
                fallback: true),
            Scope = MemoryScopeResolver.ParseScope(configuration.Resolve("agent.memory_scope")),
            MemoryCharacterLimit = PositiveInt(
                configuration.Resolve("memory.memory_char_limit"),
                DefaultMemoryCharacterLimit),
            UserCharacterLimit = PositiveInt(
                configuration.Resolve("memory.user_char_limit"),
                DefaultUserCharacterLimit),
            WriteApprovalEnabled = Boolean(configuration.Resolve("memory.write_approval")),
            NudgeInterval = NonNegativeInt(
                configuration.Resolve("memory.nudge_interval"),
                DefaultNudgeInterval),
            NotificationLevel = ParseNotificationLevel(
                configuration.Resolve("display.memory_notifications")),
        };
    }

    public static MemoryNotificationLevel ParseNotificationLevel(object? value)
        => value switch
        {
            bool boolean => boolean ? MemoryNotificationLevel.On : MemoryNotificationLevel.Off,
            _ => value?.ToString()?.Trim().ToLowerInvariant() switch
            {
                "off" or "false" or "0" or "no" => MemoryNotificationLevel.Off,
                "verbose" => MemoryNotificationLevel.Verbose,
                _ => MemoryNotificationLevel.On,
            },
        };

    private static bool Boolean(object? value)
        => Boolean(value, fallback: false);

    private static bool Boolean(object? value, bool fallback)
        => value switch
        {
            null => fallback,
            bool boolean => boolean,
            _ => value.ToString()?.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" or "on" => true,
                "false" or "0" or "no" or "off" => false,
                _ => fallback,
            },
        };

    private static int PositiveInt(object? value, int fallback)
    {
        var parsed = ConvertInt(value);
        return parsed > 0 ? parsed.Value : fallback;
    }

    private static int NonNegativeInt(object? value, int fallback)
    {
        var parsed = ConvertInt(value);
        return parsed >= 0 ? parsed.Value : fallback;
    }

    private static int? ConvertInt(object? value)
    {
        if (value is null or bool) return null;
        try
        {
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record MemoryOperation(string Action, string? Content = null, string? OldText = null);

public sealed record MemoryWriteResult(
    bool Success,
    MemoryTarget Target,
    string? Message = null,
    string? Error = null,
    string? Usage = null,
    int EntryCount = 0,
    IReadOnlyList<string>? CurrentEntries = null,
    bool Changed = false,
    string? NotificationText = null);

internal sealed record MemoryBackupWriteResult(
    MemoryWriteResult Result,
    string? BackupPath = null);

public sealed class MemoryManager : IMemorySurface
{
    public const string EntryDelimiter = "\n§\n";
    private const int MaximumMemoryFileBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan WriteLockTimeout = TimeSpan.FromSeconds(10);
    private const string Separator = "══════════════════════════════════════════════";

    private readonly MemoryScopeResolver _resolver;
    private readonly string _personaId;
    private readonly MemoryOptions _options;
    private readonly IAgentMemoryWriteGate? _writeGate;
    private readonly string? _correlationId;
    private readonly ConcurrentDictionary<string, Task<MemoryTurnSnapshot>> _snapshots =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _turnCounters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _pendingNudges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _activeNudges = new(StringComparer.Ordinal);
    private int _scope;

    public MemoryManager(
        MemoryScopeResolver resolver,
        string personaId,
        MemoryOptions? options = null,
        IAgentMemoryWriteGate? writeGate = null,
        string? correlationId = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _personaId = MemoryScopeResolver.NormalizePersonaId(personaId);
        _options = options ?? new MemoryOptions();
        _writeGate = writeGate;
        _correlationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        if (_options.MemoryCharacterLimit <= 0 || _options.UserCharacterLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Memory limits must be positive.");
        }

        if (_options.NudgeInterval < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Nudge interval cannot be negative.");
        }

        _scope = (int)_options.Scope;
    }

    public MemoryOptions Options => _options;

    public string PersonaId => _personaId;

    public MemoryScope Scope => (MemoryScope)Volatile.Read(ref _scope);

    public void SetScope(MemoryScope scope)
    {
        Volatile.Write(ref _scope, (int)scope);
        _snapshots.Clear();
    }

    public string GetPath(MemoryTarget target, MemoryScope? scope = null)
        => _resolver.Resolve(
            _personaId,
            target == MemoryTarget.User ? MemoryFileKind.User : MemoryFileKind.Memory,
            scope ?? Scope);

    public ValueTask PrepareTurnAsync(
        string sessionId,
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(userMessage);
        cancellationToken.ThrowIfCancellationRequested();

        _snapshots.TryRemove(sessionId, out _);
        _activeNudges.TryRemove(sessionId, out _);
        if (_options.Enabled && _pendingNudges.TryRemove(sessionId, out _))
        {
            _activeNudges[sessionId] = 0;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<MemoryTurnSnapshot> GetContextAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        var task = _snapshots.GetOrAdd(
            sessionId,
            _ => Task.FromResult(LoadSnapshot(Scope)));
        return GetTurnSnapshotAsync(sessionId, task, cancellationToken);
    }

    private async ValueTask<MemoryTurnSnapshot> GetTurnSnapshotAsync(
        string sessionId,
        Task<MemoryTurnSnapshot> snapshotTask,
        CancellationToken cancellationToken)
    {
        var snapshot = await snapshotTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!_activeNudges.ContainsKey(sessionId)) return snapshot;

        var target = _options.UserProfileEnabled ? "MEMORY.md or USER.md" : "MEMORY.md";
        var reminder =
            "## Memory maintenance reminder\n"
            + "Review whether recent turns introduced a durable user preference, relationship fact, "
            + "constraint, or reusable lesson. If and only if one is new and well-supported, update "
            + target + " with the memory tool. Never invent or duplicate an entry.";
        var context = string.IsNullOrWhiteSpace(snapshot.SystemContext)
            ? reminder
            : snapshot.SystemContext.TrimEnd() + "\n\n" + reminder;
        return snapshot with { SystemContext = context };
    }

    public ValueTask OnTurnCompletedAsync(
        string sessionId,
        string userMessage,
        string? assistantMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(userMessage);
        cancellationToken.ThrowIfCancellationRequested();
        _activeNudges.TryRemove(sessionId, out _);
        _snapshots.TryRemove(sessionId, out _);
        if (_options.Enabled && _options.NudgeInterval > 0)
        {
            var count = _turnCounters.AddOrUpdate(sessionId, 1, static (_, current) => current + 1);
            if (count >= _options.NudgeInterval)
            {
                _turnCounters[sessionId] = 0;
                _pendingNudges[sessionId] = 0;
            }
        }

        return ValueTask.CompletedTask;
    }

    public bool ConsumeNudge(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _pendingNudges.TryRemove(sessionId, out _);
    }

    public ValueTask OnSessionReboundAsync(string previousSessionId, string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_snapshots.TryRemove(previousSessionId, out var snapshot)) _snapshots[sessionId] = snapshot;
        if (_turnCounters.TryRemove(previousSessionId, out var counter)) _turnCounters[sessionId] = counter;
        if (_pendingNudges.TryRemove(previousSessionId, out var pending)) _pendingNudges[sessionId] = pending;
        if (_activeNudges.TryRemove(previousSessionId, out var active)) _activeNudges[sessionId] = active;
        return ValueTask.CompletedTask;
    }

    public void ClearSession(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _snapshots.TryRemove(sessionId, out _);
        _turnCounters.TryRemove(sessionId, out _);
        _pendingNudges.TryRemove(sessionId, out _);
        _activeNudges.TryRemove(sessionId, out _);
    }

    public string? FormatNotification(MemoryWriteResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Success || !result.Changed || _options.NotificationLevel == MemoryNotificationLevel.Off)
        {
            return null;
        }

        if (_options.NotificationLevel == MemoryNotificationLevel.On)
        {
            return "Memory updated";
        }

        var preview = (result.NotificationText ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (preview.Length > 120)
        {
            preview = preview[..120] + "…";
        }

        return preview.Length == 0 ? "Memory updated" : $"Memory updated: {preview}";
    }

    public Task<MemoryWriteResult> AddAsync(
        MemoryTarget target,
        string content,
        CancellationToken cancellationToken = default)
        => MutateAsync(target, entries => Add(entries, target, content), cancellationToken);

    public Task<MemoryWriteResult> ReplaceAsync(
        MemoryTarget target,
        string oldText,
        string newContent,
        CancellationToken cancellationToken = default)
        => MutateAsync(
            target,
            entries => Replace(entries, target, oldText, newContent),
            cancellationToken);

    public Task<MemoryWriteResult> RemoveAsync(
        MemoryTarget target,
        string oldText,
        CancellationToken cancellationToken = default)
        => MutateAsync(target, entries => Remove(entries, target, oldText), cancellationToken);

    public Task<MemoryWriteResult> ApplyBatchAsync(
        MemoryTarget target,
        IReadOnlyList<MemoryOperation> operations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        return MutateAsync(target, entries => ApplyBatch(entries, target, operations), cancellationToken);
    }

    internal async Task<MemoryBackupWriteResult> ApplyExactBatchWithBackupAsync(
        MemoryTarget target,
        IReadOnlyList<string> expectedEntries,
        IReadOnlyList<MemoryOperation> operations,
        string backupDirectory,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedEntries);
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TargetEnabled(target))
        {
            return new MemoryBackupWriteResult(Failure(
                target,
                Array.Empty<string>(),
                "Persistent memory is disabled."));
        }

        var path = GetPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await AcquireLockAsync(path, cancellationToken).ConfigureAwait(false);
        var current = ReadEntries(path).ToList();
        if (!current.SequenceEqual(expectedEntries, StringComparer.Ordinal))
        {
            return new MemoryBackupWriteResult(Failure(
                target,
                current,
                "Memory changed after the curator prepared its plan. No operations were applied; retry curation."));
        }

        var outcome = ApplyExactBatch(current, target, operations);
        if (!outcome.Result.Success || !outcome.Result.Changed)
        {
            return new MemoryBackupWriteResult(outcome.Result);
        }

        var backupPath = await WriteVersionedBackupAsync(
            backupDirectory,
            current: expectedEntries,
            timestamp,
            "pre-curation",
            cancellationToken).ConfigureAwait(false);
        await WriteAtomicAsync(path, current, cancellationToken).ConfigureAwait(false);
        return new MemoryBackupWriteResult(outcome.Result, backupPath);
    }

    internal async Task<MemoryBackupWriteResult> RestoreExactBackupAsync(
        MemoryTarget target,
        string backupPath,
        string allowedBackupDirectory,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(allowedBackupDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TargetEnabled(target))
        {
            return new MemoryBackupWriteResult(Failure(
                target,
                Array.Empty<string>(),
                "Persistent memory is disabled."));
        }

        var allowedRoot = Path.GetFullPath(allowedBackupDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(backupPath);
        if (!candidate.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase)
            || !candidate.EndsWith(".MEMORY.md", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(candidate))
        {
            return new MemoryBackupWriteResult(Failure(
                target,
                ReadLiveEntries(target),
                "The requested curator backup is outside the active memory backup directory or does not exist."));
        }

        IReadOnlyList<string> restored;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            restored = ReadEntries(candidate, allowMissing: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new MemoryBackupWriteResult(Failure(
                target,
                ReadLiveEntries(target),
                "The requested curator backup could not be read."));
        }

        var path = GetPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await AcquireLockAsync(path, cancellationToken).ConfigureAwait(false);
        var current = ReadEntries(path).ToList();
        if (current.SequenceEqual(restored, StringComparer.Ordinal))
        {
            return new MemoryBackupWriteResult(Success(
                target,
                current,
                "Memory already matches the selected backup."));
        }

        var safetyBackup = await WriteVersionedBackupAsync(
            allowedBackupDirectory,
            current,
            timestamp,
            "pre-rollback",
            cancellationToken).ConfigureAwait(false);
        await WriteAtomicAsync(path, restored, cancellationToken).ConfigureAwait(false);
        return new MemoryBackupWriteResult(
            Success(
                target,
                restored,
                "Memory restored from curator backup.",
                changed: true),
            safetyBackup);
    }

    public IReadOnlyList<string> ReadLiveEntries(MemoryTarget target)
        => ReadEntries(GetPath(target));

    private MemoryTurnSnapshot LoadSnapshot(MemoryScope scope)
    {
        if (!_options.Enabled) return MemoryTurnSnapshot.Empty;

        var memoryEntries = ReadPromptEntries(GetPath(MemoryTarget.Memory, scope), out var memoryUnavailable);
        var userUnavailable = false;
        var userEntries = _options.UserProfileEnabled
            ? ReadPromptEntries(GetPath(MemoryTarget.User, scope), out userUnavailable)
            : Array.Empty<string>();
        var memoryCharacters = CountEntries(memoryEntries);
        var userCharacters = CountEntries(userEntries);
        var memoryBlock = RenderBlock(
            MemoryTarget.Memory,
            memoryUnavailable ? ["[MEMORY.md is temporarily unavailable.]"]
                : SanitizeForSnapshot(memoryEntries, "MEMORY.md", _options.MemoryCharacterLimit),
            memoryCharacters,
            _options.MemoryCharacterLimit);
        var userBlock = RenderBlock(
            MemoryTarget.User,
            userUnavailable ? ["[USER.md is temporarily unavailable.]"]
                : SanitizeForSnapshot(userEntries, "USER.md", _options.UserCharacterLimit),
            userCharacters,
            _options.UserCharacterLimit);
        return new MemoryTurnSnapshot(
            string.Join("\n\n", new[] { memoryBlock, userBlock }.Where(value => value.Length > 0)),
            memoryCharacters,
            _options.MemoryCharacterLimit,
            userCharacters,
            _options.UserCharacterLimit);
    }

    private async Task<MemoryWriteResult> MutateAsync(
        MemoryTarget target,
        Func<List<string>, Mutation> mutation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TargetEnabled(target))
        {
            return Failure(
                target,
                Array.Empty<string>(),
                target == MemoryTarget.User
                    ? "Persistent user profile memory is disabled."
                    : "Persistent memory is disabled.");
        }
        var path = GetPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lease = await AcquireLockAsync(path, cancellationToken).ConfigureAwait(false);
        var entries = ReadEntries(path).ToList();
        var outcome = mutation(entries);
        if (!outcome.Result.Success || !outcome.Result.Changed)
        {
            return outcome.Result;
        }

        await WriteAtomicAsync(path, entries, cancellationToken).ConfigureAwait(false);
        return outcome.Result;
    }

    private bool TargetEnabled(MemoryTarget target)
        => _options.Enabled && (target != MemoryTarget.User || _options.UserProfileEnabled);

    private Mutation Add(
        List<string> entries,
        MemoryTarget target,
        string content,
        bool enforceLimit = true)
    {
        content = content?.Trim() ?? string.Empty;
        if (content.Length == 0)
        {
            return Mutation.Unchanged(Failure(target, entries, "Content cannot be empty."));
        }

        var trustGate = FirstTrustGateError(target, content);
        if (trustGate is not null)
        {
            return Mutation.Unchanged(Failure(target, entries, trustGate));
        }

        var threat = FirstThreatError(content);
        if (threat is not null)
        {
            return Mutation.Unchanged(Failure(target, entries, threat));
        }

        if (entries.Contains(content, StringComparer.Ordinal))
        {
            return Mutation.Unchanged(Success(target, entries, "Entry already exists (no duplicate added)."));
        }

        var candidate = entries.Append(content).ToArray();
        if (enforceLimit && CountEntries(candidate) > Limit(target))
        {
            return Mutation.Unchanged(Failure(
                target,
                entries,
                "Adding this entry would exceed the character limit. Consolidate existing entries and retry."));
        }

        entries.Add(content);
        return Mutation.Changed(Success(target, entries, "Entry added.", content, changed: true));
    }

    private Mutation Replace(
        List<string> entries,
        MemoryTarget target,
        string oldText,
        string newContent,
        bool enforceLimit = true)
    {
        oldText = oldText?.Trim() ?? string.Empty;
        newContent = newContent?.Trim() ?? string.Empty;
        if (oldText.Length == 0)
        {
            return Mutation.Unchanged(Failure(target, entries, "old_text cannot be empty."));
        }

        if (newContent.Length == 0)
        {
            return Mutation.Unchanged(Failure(
                target,
                entries,
                "new content cannot be empty. Use remove to delete entries."));
        }

        var trustGate = FirstTrustGateError(target, newContent);
        if (trustGate is not null)
        {
            return Mutation.Unchanged(Failure(target, entries, trustGate));
        }

        var threat = FirstThreatError(newContent);
        if (threat is not null)
        {
            return Mutation.Unchanged(Failure(target, entries, threat));
        }

        var match = FindUniqueMatch(entries, oldText);
        if (match.Error is not null)
        {
            return Mutation.Unchanged(Failure(target, entries, match.Error));
        }

        var candidate = entries.ToArray();
        candidate[match.Index] = newContent;
        if (enforceLimit && CountEntries(candidate) > Limit(target))
        {
            return Mutation.Unchanged(Failure(target, entries, "Replacement would exceed the character limit."));
        }

        entries[match.Index] = newContent;
        return Mutation.Changed(Success(target, entries, "Entry replaced.", newContent, changed: true));
    }

    private Mutation Remove(List<string> entries, MemoryTarget target, string oldText)
    {
        oldText = oldText?.Trim() ?? string.Empty;
        if (oldText.Length == 0)
        {
            return Mutation.Unchanged(Failure(target, entries, "old_text cannot be empty."));
        }

        var match = FindUniqueMatch(entries, oldText);
        if (match.Error is not null)
        {
            return Mutation.Unchanged(Failure(target, entries, match.Error));
        }

        var removed = entries[match.Index];
        entries.RemoveAt(match.Index);
        return Mutation.Changed(Success(target, entries, "Entry removed.", removed, changed: true));
    }

    private Mutation ApplyBatch(
        List<string> entries,
        MemoryTarget target,
        IReadOnlyList<MemoryOperation> operations)
    {
        if (operations.Count == 0)
        {
            return Mutation.Unchanged(Failure(target, entries, "operations list is empty."));
        }

        var working = entries.ToList();
        var notifications = new List<string>();
        foreach (var (operation, index) in operations.Select((item, index) => (item, index)))
        {
            var action = operation.Action?.Trim().ToLowerInvariant();
            Mutation applied = action switch
            {
                "add" => Add(working, target, operation.Content ?? string.Empty, enforceLimit: false),
                "replace" => Replace(
                    working,
                    target,
                    operation.OldText ?? string.Empty,
                    operation.Content ?? string.Empty,
                    enforceLimit: false),
                "remove" => Remove(working, target, operation.OldText ?? string.Empty),
                _ => Mutation.Unchanged(Failure(target, working, $"Operation {index + 1}: unknown action.")),
            };
            if (!applied.Result.Success)
            {
                return Mutation.Unchanged(applied.Result with
                {
                    Error = $"Operation {index + 1}: {applied.Result.Error} No operations were applied.",
                    CurrentEntries = entries.ToArray(),
                });
            }

            if (applied.Result.Changed && applied.Result.NotificationText is not null)
            {
                notifications.Add(applied.Result.NotificationText);
            }
        }

        if (CountEntries(working) > Limit(target))
        {
            return Mutation.Unchanged(Failure(
                target,
                entries,
                "The final batch result would exceed the character limit. No operations were applied."));
        }

        entries.Clear();
        entries.AddRange(working);
        return notifications.Count == 0
            ? Mutation.Unchanged(Success(target, entries, "Batch made no changes."))
            : Mutation.Changed(Success(
                target,
                entries,
                $"Applied {operations.Count} operation(s).",
                string.Join("; ", notifications),
                changed: true));
    }

    private Mutation ApplyExactBatch(
        List<string> entries,
        MemoryTarget target,
        IReadOnlyList<MemoryOperation> operations)
    {
        if (operations.Count == 0)
        {
            return Mutation.Unchanged(Failure(target, entries, "operations list is empty."));
        }

        var original = entries.ToArray();
        var working = entries.ToList();
        foreach (var (operation, index) in operations.Select((item, index) => (item, index)))
        {
            var action = operation.Action?.Trim().ToLowerInvariant();
            var oldText = operation.OldText?.Trim() ?? string.Empty;
            if (oldText.Length == 0)
            {
                return Mutation.Unchanged(Failure(
                    target,
                    original,
                    $"Operation {index + 1}: old_text cannot be empty. No operations were applied."));
            }

            var match = working.FindIndex(entry => string.Equals(entry, oldText, StringComparison.Ordinal));
            if (match < 0)
            {
                return Mutation.Unchanged(Failure(
                    target,
                    original,
                    $"Operation {index + 1}: no exact entry matched old_text. No operations were applied."));
            }

            if (action == "remove")
            {
                working.RemoveAt(match);
                continue;
            }

            if (action != "replace")
            {
                return Mutation.Unchanged(Failure(
                    target,
                    original,
                    $"Operation {index + 1}: curator batches support only replace/remove. No operations were applied."));
            }

            var content = operation.Content?.Trim() ?? string.Empty;
            if (content.Length == 0)
            {
                return Mutation.Unchanged(Failure(
                    target,
                    original,
                    $"Operation {index + 1}: replacement content cannot be empty. No operations were applied."));
            }

            var trustGate = FirstTrustGateError(target, content);
            if (trustGate is not null)
            {
                return Mutation.Unchanged(Failure(
                    target,
                    original,
                    $"Operation {index + 1}: {trustGate} No operations were applied."));
            }

            var threat = FirstThreatError(content);
            if (threat is not null)
            {
                return Mutation.Unchanged(Failure(
                    target,
                    original,
                    $"Operation {index + 1}: {threat} No operations were applied."));
            }

            working[match] = content;
        }

        if (working.Count != working.Distinct(StringComparer.Ordinal).Count())
        {
            return Mutation.Unchanged(Failure(
                target,
                original,
                "The curator plan would create duplicate entries. No operations were applied."));
        }

        if (CountEntries(working) > Limit(target))
        {
            return Mutation.Unchanged(Failure(
                target,
                original,
                "The curator plan would exceed the character limit. No operations were applied."));
        }

        if (working.SequenceEqual(original, StringComparer.Ordinal))
        {
            return Mutation.Unchanged(Success(target, entries, "Curator batch made no changes."));
        }

        entries.Clear();
        entries.AddRange(working);
        return Mutation.Changed(Success(
            target,
            entries,
            $"Applied {operations.Count} curator operation(s).",
            changed: true));
    }

    private MemoryWriteResult Success(
        MemoryTarget target,
        IReadOnlyList<string> entries,
        string message,
        string? notification = null,
        bool changed = false)
    {
        var current = CountEntries(entries);
        var limit = Limit(target);
        var percent = limit == 0 ? 0 : Math.Min(100, current * 100 / limit);
        return new MemoryWriteResult(
            true,
            target,
            message,
            Usage: $"{percent}% — {current.ToString("N0", CultureInfo.InvariantCulture)}/{limit.ToString("N0", CultureInfo.InvariantCulture)} chars",
            EntryCount: entries.Count,
            Changed: changed,
            NotificationText: notification);
    }

    private MemoryWriteResult Failure(
        MemoryTarget target,
        IReadOnlyList<string> entries,
        string error)
    {
        var current = CountEntries(entries);
        var limit = Limit(target);
        return new MemoryWriteResult(
            false,
            target,
            Error: error,
            Usage: $"{current.ToString("N0", CultureInfo.InvariantCulture)}/{limit.ToString("N0", CultureInfo.InvariantCulture)}",
            EntryCount: entries.Count,
            CurrentEntries: entries.ToArray());
    }

    private int Limit(MemoryTarget target)
        => target == MemoryTarget.User
            ? _options.UserCharacterLimit
            : _options.MemoryCharacterLimit;

    private static (int Index, string? Error) FindUniqueMatch(
        IReadOnlyList<string> entries,
        string oldText)
    {
        var matches = entries
            .Select((entry, index) => (entry, index))
            .Where(item => item.entry.Contains(oldText, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length == 0)
        {
            return (-1, $"No entry matched '{oldText}'.");
        }

        if (matches.Select(item => item.entry).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return (-1, $"Multiple entries matched '{oldText}'. Be more specific.");
        }

        return (matches[0].index, null);
    }

    private IReadOnlyList<string> SanitizeForSnapshot(
        IEnumerable<string> entries,
        string filename,
        int limit)
    {
        var result = new List<string>();
        var used = 0;
        var omitted = 0;
        foreach (var entry in entries)
        {
            if (entry.Length > PromptThreatScanner.MaxScanCharacters || CountCharacters(entry) > limit)
            {
                omitted++;
                continue;
            }
            string sanitized;
            if (_writeGate?.IsExcludedFromActiveMemory(entry, out var exclusionReason) == true)
            {
                sanitized = $"[BLOCKED: {filename} entry is excluded by the trust gate ({exclusionReason}).]";
            }
            else
            {
                var findings = PromptThreatScanner.Scan(entry, PromptThreatScope.Strict);
                sanitized = findings.Count == 0
                    ? SharedTrust.SecretRedactor.Redact(entry)
                    : $"[BLOCKED: {filename} entry contained threat pattern(s): {string.Join(", ", findings)}.]";
            }
            var characters = CountCharacters(sanitized) + (result.Count == 0 ? 0 : CountCharacters(EntryDelimiter));
            if (characters > limit - used)
            {
                omitted++;
                continue;
            }
            result.Add(sanitized);
            used += characters;
        }
        if (omitted > 0) result.Add($"[{filename}: {omitted} entries omitted to fit the configured memory budget.]");
        return result;
    }

    private string? FirstTrustGateError(MemoryTarget target, string content)
    {
        if (_writeGate is null)
        {
            return null;
        }

        var threats = PromptThreatScanner.Scan(content, PromptThreatScope.Strict);
        var verdict = _writeGate.Evaluate(new AgentMemoryWriteRequest
        {
            Content = content,
            Target = target == MemoryTarget.User ? "user" : "memory",
            SourceKind = "agent-memory",
            SourceId = "memory-candidate:" + SharedTrust.ContentSignature.Compute(content),
            CorrelationId = _correlationId,
            ThreatCodes = threats,
        });
        if (verdict.Allowed)
        {
            return null;
        }

        var reason = verdict.Reasons.FirstOrDefault() ?? "trust-policy";
        return verdict.Action == AgentMemoryWriteAction.Quarantine
            ? $"Blocked: content matches a threat pattern or trust boundary and was quarantined "
                + $"for user review ({verdict.QuarantineId ?? "recorded"}; {reason})."
            : $"Blocked by the memory trust gate ({reason}).";
    }

    private static string? FirstThreatError(string content)
    {
        if (content.Length > PromptThreatScanner.MaxScanCharacters)
            return "The memory entry is too long to inspect. Split it into smaller entries.";
        if (content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Contains(EntryDelimiter, StringComparison.Ordinal))
            return "The memory entry delimiter is reserved. Add individual entries separately.";
        if (SharedTrust.SecretRedactor.ContainsSecretShape(content))
            return "Credentials and secret tokens cannot be saved to memory.";
        var findings = PromptThreatScanner.Scan(content, PromptThreatScope.Strict);
        if (findings.Count == 0)
        {
            return null;
        }

        var first = findings[0];
        return first.StartsWith("invisible_unicode_", StringComparison.Ordinal)
            ? $"Blocked: content contains invisible unicode character "
                + $"{first["invisible_unicode_".Length..]} (possible injection)."
            : $"Blocked: content matches threat pattern '{first}'. Content is injected "
                + "into the system prompt and must not contain injection or exfiltration payloads.";
    }

    private static string RenderBlock(
        MemoryTarget target,
        IReadOnlyList<string> entries,
        int characters,
        int limit)
    {
        if (entries.Count == 0)
        {
            return string.Empty;
        }

        var percent = Math.Min(100, characters * 100 / limit);
        var header = target == MemoryTarget.User
            ? $"USER PROFILE (who the user is) [{percent}% — {characters.ToString("N0", CultureInfo.InvariantCulture)}/{limit.ToString("N0", CultureInfo.InvariantCulture)} chars]"
            : $"MEMORY (your personal notes) [{percent}% — {characters.ToString("N0", CultureInfo.InvariantCulture)}/{limit.ToString("N0", CultureInfo.InvariantCulture)} chars]";
        return $"{Separator}\n{header}\n{Separator}\n{string.Join(EntryDelimiter, entries)}";
    }

    private static IReadOnlyList<string> ReadEntries(string path, bool allowMissing = true)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaximumMemoryFileBytes)
                throw new IOException("The memory file exceeds its supported size.");
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var text = new StringBuilder();
            var buffer = new char[4096];
            int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (text.Length > MaximumMemoryFileBytes - count)
                    throw new IOException("The memory file exceeds its supported size.");
                text.Append(buffer, 0, count);
            }
            return ParseEntries(text.ToString());
        }
        catch (FileNotFoundException) when (allowMissing) { return Array.Empty<string>(); }
        catch (DirectoryNotFoundException) when (allowMissing) { return Array.Empty<string>(); }
        catch (DecoderFallbackException exception) { throw new IOException("The memory file contains invalid text.", exception); }
    }

    private static IReadOnlyList<string> ReadPromptEntries(string path, out bool unavailable)
    {
        try
        {
            var entries = ReadEntries(path);
            unavailable = false;
            return entries;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            unavailable = true;
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> ParseEntries(string raw)
    {
        raw = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        return raw.Split(EntryDelimiter, StringSplitOptions.None)
            .Select(entry => entry.Trim())
            .Where(entry => entry.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static int CountEntries(IEnumerable<string> entries)
        => CountCharacters(string.Join(EntryDelimiter, entries));

    private static int CountCharacters(string value) => value.EnumerateRunes().Count();

    private static async Task<FileStream> AcquireLockAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var lockPath = path + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException) when (started.Elapsed < WriteLockTimeout)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(15), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteAtomicAsync(
        string path,
        IReadOnlyList<string> entries,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(
            directory,
            $".mem_{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                await writer.WriteAsync(string.Join(EntryDelimiter, entries).AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
            }
        }
    }

    private static async Task<string> WriteVersionedBackupAsync(
        string backupDirectory,
        IReadOnlyList<string> current,
        DateTimeOffset timestamp,
        string reason,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(backupDirectory);
        var raw = string.Join(EntryDelimiter, current);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))
            .ToLowerInvariant()[..12];
        var filename = $"{timestamp.UtcDateTime:yyyyMMdd-HHmmss.fffffff'Z'}-{reason}-{digest}-{Guid.NewGuid():N}.MEMORY.md";
        var path = Path.Combine(backupDirectory, filename);
        var temporaryPath = path + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                await writer.WriteAsync(raw.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: false);
            return path;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
            }
        }
    }

    private sealed record Mutation(MemoryWriteResult Result)
    {
        public static Mutation Changed(MemoryWriteResult result) => new(result with { Changed = true });

        public static Mutation Unchanged(MemoryWriteResult result) => new(result with { Changed = false });
    }
}

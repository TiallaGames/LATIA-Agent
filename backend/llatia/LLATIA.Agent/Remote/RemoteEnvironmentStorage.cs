using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLATIA.Agent.Execution.Backends;

namespace LLATIA.Agent.Remote;

internal sealed class RemoteEnvironmentStorage
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private readonly string _directory;
    private readonly string _environmentsPath;
    private readonly string _cachePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RemoteEnvironmentStorage(string directory)
    {
        _directory = Path.GetFullPath(directory ?? throw new ArgumentNullException(nameof(directory)));
        EnsureSafeDirectory(_directory);
        _environmentsPath = Path.Combine(_directory, "environments.json");
        _cachePath = Path.Combine(_directory, "offline-cache.json");
    }

    public string Directory => _directory;

    public IReadOnlyList<RemoteEnvironmentDefinition> LoadDefinitions()
    {
        try
        {
            if (!File.Exists(_environmentsPath))
            {
                return [];
            }
            var document = JsonSerializer.Deserialize<EnvironmentDocument>(
                File.ReadAllText(_environmentsPath, Encoding.UTF8),
                JsonOptions);
            return document?.Environments
                .Select(definition => definition.NormalizeAndValidate())
                .Where(definition => definition.Kind != WorkspaceExecutionBackendKind.LocalSandbox)
                .DistinctBy(definition => definition.Id, StringComparer.Ordinal)
                .OrderBy(definition => definition.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray() ?? [];
        }
        catch (Exception exception) when (exception is IOException or JsonException or ArgumentException)
        {
            return [];
        }
    }

    public IReadOnlyList<CachedRemoteEnvironment> LoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath))
            {
                return [];
            }
            return JsonSerializer.Deserialize<CacheDocument>(
                       File.ReadAllText(_cachePath, Encoding.UTF8),
                       JsonOptions)?.Environments
                   ?? [];
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            return [];
        }
    }

    public async ValueTask SaveDefinitionsAsync(
        IReadOnlyCollection<RemoteEnvironmentDefinition> definitions,
        CancellationToken cancellationToken)
    {
        var normalized = definitions
            .Where(definition => definition.Kind != WorkspaceExecutionBackendKind.LocalSandbox)
            .Select(definition => definition.NormalizeAndValidate())
            .DistinctBy(definition => definition.Id, StringComparer.Ordinal)
            .OrderBy(definition => definition.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        await WriteAtomicAsync(
            _environmentsPath,
            new EnvironmentDocument(1, normalized),
            cancellationToken).ConfigureAwait(false);
    }

    public ValueTask SaveCacheAsync(
        IReadOnlyCollection<CachedRemoteEnvironment> cache,
        CancellationToken cancellationToken) =>
        WriteAtomicAsync(
            _cachePath,
            new CacheDocument(
                1,
                cache.OrderBy(item => item.EnvironmentId, StringComparer.Ordinal).ToArray()),
            cancellationToken);

    private async ValueTask WriteAtomicAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureSafeDirectory(_directory);
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = new FileStream(
                                 temporary,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 16 * 1024,
                                 FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken)
                        .ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                try
                {
                    File.Delete(temporary);
                }
                catch
                {
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void EnsureSafeDirectory(string path)
    {
        System.IO.Directory.CreateDirectory(path);
        var info = new DirectoryInfo(path);
        info.Refresh();
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
        {
            throw new IOException("The remote-environment state directory cannot be a link or reparse point.");
        }
    }

    private sealed record EnvironmentDocument(int Version, IReadOnlyList<RemoteEnvironmentDefinition> Environments);

    private sealed record CacheDocument(int Version, IReadOnlyList<CachedRemoteEnvironment> Environments);
}

internal sealed record CachedRemoteEnvironment(
    string EnvironmentId,
    RemoteLifecycleState LastState,
    string Detail,
    DateTimeOffset UpdatedUtc,
    string? HelperVersion,
    IReadOnlyList<BackendBackgroundTask> BackgroundTasks);

internal static class RemoteOperationFingerprint
{
    public static string ForCommand(BackendCommandRequest request) => Hash(JsonSerializer.Serialize(new
    {
        operation = (int)request.Operation,
        request.Executable,
        arguments = request.Arguments,
        request.WorkingDirectory,
        environment = request.Environment
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new[] { pair.Key, pair.Value })
            .ToArray(),
        standardInputSha256 = Hash(request.StandardInput ?? string.Empty),
        timeoutMilliseconds = request.Timeout.TotalMilliseconds,
        request.MaximumOutputBytes,
        sideEffect = (int)request.SideEffect,
        request.RunInBackground,
    }));

    public static string ForFile(BackendFileRequest request, BackendOperationKind operation) =>
        Hash(JsonSerializer.Serialize(new
        {
            operation = (int)operation,
            request.Path,
            contentSha256 = Hash(request.Content ?? []),
            request.Recursive,
            request.MaximumBytes,
        }));

    private static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));

    private static string Hash(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
}

internal enum RemoteOperationDisposition
{
    New,
    Completed,
    Uncertain,
    Conflict,
}

internal sealed record RemoteOperationBeginResult(
    RemoteOperationDisposition Disposition,
    BackendExecutionResult? CompletedResult);

internal sealed class RemoteOperationRecoveryRequiredException : UnauthorizedAccessException
{
    public RemoteOperationRecoveryRequiredException(string message) : base(message)
    {
    }
}

internal sealed class RemoteOperationLedger
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaximumEntries = 2_000;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, LedgerEntry> _entries = new(StringComparer.Ordinal);
    private bool _recoveryRequired;
    private string _recoveryReason = string.Empty;

    public RemoteOperationLedger(string directory)
    {
        _path = Path.Combine(Path.GetFullPath(directory), "operation-ledger.json");
        Load();
    }

    public async ValueTask<RemoteOperationLedgerSnapshot> InspectAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return new RemoteOperationLedgerSnapshot(
                !_recoveryRequired,
                _entries.Values
                    .Where(entry => entry.State == LedgerState.Uncertain)
                    .Select(entry => entry.Key)
                    .Order(StringComparer.Ordinal)
                    .ToArray());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<RemoteOperationBeginResult> BeginAsync(
        string environmentId,
        string environmentFingerprint,
        string idempotencyKey,
        BackendOperationKind operation,
        string requestFingerprint,
        string requestId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestFingerprint);
        var key = HashKey(environmentId, environmentFingerprint, idempotencyKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfRecoveryRequired();
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.Operation != operation
                    || !string.Equals(existing.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
                {
                    return new RemoteOperationBeginResult(RemoteOperationDisposition.Conflict, null);
                }
                return existing.State == LedgerState.Completed
                    ? new RemoteOperationBeginResult(
                        RemoteOperationDisposition.Completed,
                        existing.ToResult(requestId))
                    : new RemoteOperationBeginResult(RemoteOperationDisposition.Uncertain, null);
            }
            Prune(MaximumEntries - 1);
            if (_entries.Count >= MaximumEntries)
            {
                _recoveryRequired = true;
                _recoveryReason =
                    "The remote-operation ledger reached its safety capacity because unresolved outcomes cannot be pruned. " +
                    "Reconcile those operations before starting another side effect.";
                throw new RemoteOperationRecoveryRequiredException(_recoveryReason);
            }
            _entries[key] = new LedgerEntry(
                key,
                environmentId,
                environmentFingerprint,
                operation,
                requestFingerprint,
                LedgerState.Started,
                DateTimeOffset.UtcNow,
                null,
                null,
                false,
                false,
                null,
                null,
                null,
                null);
            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
            return new RemoteOperationBeginResult(RemoteOperationDisposition.New, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask CompleteAsync(
        string environmentId,
        string environmentFingerprint,
        string idempotencyKey,
        string requestFingerprint,
        BackendExecutionResult result,
        CancellationToken cancellationToken) =>
        SetStateAsync(
            environmentId,
            environmentFingerprint,
            idempotencyKey,
            requestFingerprint,
            LedgerState.Completed,
            result,
            cancellationToken);

    public ValueTask MarkUncertainAsync(
        string environmentId,
        string environmentFingerprint,
        string idempotencyKey,
        string requestFingerprint,
        CancellationToken cancellationToken) =>
        SetStateAsync(
            environmentId,
            environmentFingerprint,
            idempotencyKey,
            requestFingerprint,
            LedgerState.Uncertain,
            null,
            cancellationToken);

    private async ValueTask SetStateAsync(
        string environmentId,
        string environmentFingerprint,
        string idempotencyKey,
        string requestFingerprint,
        LedgerState state,
        BackendExecutionResult? result,
        CancellationToken cancellationToken)
    {
        var key = HashKey(environmentId, environmentFingerprint, idempotencyKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfRecoveryRequired();
            if (!_entries.TryGetValue(key, out var existing)
                || !string.Equals(existing.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
            {
                _recoveryRequired = true;
                _recoveryReason = "An operation ledger transition did not match its persisted request fingerprint.";
                throw new RemoteOperationRecoveryRequiredException(_recoveryReason);
            }
            var summaryTruncated = (result?.StandardOutput?.Length ?? 0) > 4096
                                   || (result?.StandardError?.Length ?? 0) > 4096;
            _entries[key] = existing with
            {
                State = state,
                CompletedUtc = DateTimeOffset.UtcNow,
                ExitCode = result?.ExitCode,
                TimedOut = result?.TimedOut ?? false,
                Truncated = (result?.Truncated ?? false) || summaryTruncated,
                StandardOutputSummary = Clip(result?.StandardOutput, 4096),
                StandardErrorSummary = Clip(result?.StandardError, 4096),
                WorkingDirectory = result?.WorkingDirectory,
                BackgroundTaskId = result?.BackgroundTaskId,
            };
            await SaveCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }
            var document = JsonSerializer.Deserialize<LedgerDocument>(
                File.ReadAllText(_path, Encoding.UTF8),
                JsonOptions);
            if (document is null || document.Version != 3 || document.Entries is null)
            {
                throw new JsonException("Unknown or incomplete operation ledger schema.");
            }
            foreach (var entry in document.Entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Key)
                    || string.IsNullOrWhiteSpace(entry.RequestFingerprint)
                    || string.IsNullOrWhiteSpace(entry.EnvironmentFingerprint)
                    || _entries.ContainsKey(entry.Key))
                {
                    throw new JsonException("Operation ledger contains an invalid or duplicate entry.");
                }
                _entries[entry.Key] = entry.State == LedgerState.Started
                    ? entry with { State = LedgerState.Uncertain }
                    : entry;
            }
            Prune();
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            _recoveryRequired = true;
            _recoveryReason =
                "The Desktop remote-operation ledger is damaged or has an unsupported schema. " +
                "It was preserved unchanged; reconcile side effects before repairing it.";
        }
    }

    private async ValueTask SaveCoreAsync(CancellationToken cancellationToken)
    {
        var temporary = _path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                        stream,
                        new LedgerDocument(3, _entries.Values.OrderBy(entry => entry.StartedUtc).ToArray()),
                        JsonOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch
            {
            }
        }
    }

    private void Prune(int maximumEntries = MaximumEntries)
    {
        foreach (var entry in _entries.Values
                     .Where(entry => entry.State == LedgerState.Completed)
                     .OrderBy(entry => entry.CompletedUtc ?? entry.StartedUtc)
                     .Take(Math.Max(0, _entries.Count - maximumEntries))
                     .ToArray())
        {
            _entries.Remove(entry.Key);
        }
    }

    private static string HashKey(
        string environmentId,
        string environmentFingerprint,
        string idempotencyKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{environmentId}\0{environmentFingerprint}\0{idempotencyKey}")))
            .ToLowerInvariant();

    private void ThrowIfRecoveryRequired()
    {
        if (_recoveryRequired)
        {
            throw new RemoteOperationRecoveryRequiredException(_recoveryReason);
        }
    }

    private static string? Clip(string? value, int maximum) => string.IsNullOrEmpty(value)
        ? value
        : value.Length <= maximum ? value : value[..maximum];

    private enum LedgerState
    {
        Started,
        Completed,
        Uncertain,
    }

    private sealed record LedgerEntry(
        string Key,
        string EnvironmentId,
        string EnvironmentFingerprint,
        BackendOperationKind Operation,
        string RequestFingerprint,
        LedgerState State,
        DateTimeOffset StartedUtc,
        DateTimeOffset? CompletedUtc,
        int? ExitCode,
        bool TimedOut,
        bool Truncated,
        string? StandardOutputSummary,
        string? StandardErrorSummary,
        string? WorkingDirectory,
        string? BackgroundTaskId)
    {
        public BackendExecutionResult ToResult(string requestId) => new(
            requestId,
            ExitCode ?? -1,
            "[replayed ledger summary]" +
            (string.IsNullOrEmpty(StandardOutputSummary) ? string.Empty : Environment.NewLine + StandardOutputSummary),
            string.IsNullOrEmpty(StandardErrorSummary)
                ? string.Empty
                : "[replayed ledger summary]" + Environment.NewLine + StandardErrorSummary,
            TimedOut,
            Truncated,
            WorkingDirectory ?? string.Empty,
            BackgroundTaskId,
            ReplayedFromLedger: true);
    }

    private sealed record LedgerDocument(int Version, IReadOnlyList<LedgerEntry> Entries);
}

internal sealed record RemoteOperationLedgerSnapshot(
    bool Healthy,
    IReadOnlyList<string> UncertainKeys);

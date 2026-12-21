using System.Collections.Concurrent;
using System.Text.Json;

namespace LLATIA.Core.Automations;

public sealed record ProactiveCompanionStateReadResult(
    bool Succeeded,
    ProactiveCompanionState State,
    bool RecoveredFromCorruption = false,
    string? RecoveryPath = null,
    string? Error = null)
{
    public static ProactiveCompanionStateReadResult Success(
        ProactiveCompanionState state) => new(true, state);

    public static ProactiveCompanionStateReadResult Failure(string error) =>
        new(false, ProactiveCompanionState.CreateDefault(), Error: error);
}

public sealed record ProactiveCompanionStateWriteResult(bool Succeeded, string? Error = null)
{
    public static ProactiveCompanionStateWriteResult Success { get; } = new(true);

    public static ProactiveCompanionStateWriteResult Failure(string error) =>
        new(false, string.IsNullOrWhiteSpace(error)
            ? "Proactive companion state could not be saved."
            : error);
}

public interface IProactiveCompanionStateStore
{
    ValueTask<ProactiveCompanionStateReadResult> ReadAsync(
        CancellationToken cancellationToken = default);

    ValueTask<ProactiveCompanionStateWriteResult> WriteAsync(
        ProactiveCompanionState state,
        CancellationToken cancellationToken = default);
}

public sealed class ProactiveCompanionJsonStateStore : IProactiveCompanionStateStore
{
    private const int CurrentVersion = 1;
    private const long MaximumFileBytes = 1024 * 1024;
    private const int MaximumSceneEntries = 128;
    private const int MaximumSceneIdCharacters = 128;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathGates =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate;

    public ProactiveCompanionJsonStateStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _gate = PathGates.GetOrAdd(_path, static _ => new SemaphoreSlim(1, 1));
    }

    public async ValueTask<ProactiveCompanionStateReadResult> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return ProactiveCompanionStateReadResult.Success(
                    ProactiveCompanionState.CreateDefault());
            }

            try
            {
                var info = new FileInfo(_path);
                if (info.Length > MaximumFileBytes)
                {
                    throw new InvalidDataException("Proactive companion state exceeds its size limit.");
                }

                await using var stream = new FileStream(
                    _path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 16 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var file = await JsonSerializer.DeserializeAsync<StateFile>(
                    stream,
                    Json,
                    cancellationToken).ConfigureAwait(false);
                if (file is null || file.Version != CurrentVersion || file.State is null)
                {
                    throw new InvalidDataException("Proactive companion state has an unsupported format.");
                }
                Validate(file.State);
                return ProactiveCompanionStateReadResult.Success(Normalize(file.State));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is JsonException
                    or InvalidDataException
                    or FormatException
                    or OverflowException)
            {
                var recoveryPath = QuarantineCorruptFile();
                return new ProactiveCompanionStateReadResult(
                    Succeeded: true,
                    State: ProactiveCompanionState.CreateDefault(),
                    RecoveredFromCorruption: true,
                    RecoveryPath: recoveryPath,
                    Error: "Corrupt proactive companion state was reset to safe defaults.");
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or NotSupportedException)
            {
                return ProactiveCompanionStateReadResult.Failure(
                    "Proactive companion state is unavailable and proactive delivery was stopped.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<ProactiveCompanionStateWriteResult> WriteAsync(
        ProactiveCompanionState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        try
        {
            Validate(state);
        }
        catch (Exception exception) when (
            exception is InvalidDataException or FormatException or OverflowException)
        {
            return ProactiveCompanionStateWriteResult.Failure(exception.Message);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var tempPath = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    new StateFile(CurrentVersion, Normalize(state)),
                    Json,
                    cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (new FileInfo(tempPath).Length > MaximumFileBytes)
            {
                return ProactiveCompanionStateWriteResult.Failure(
                    "Proactive companion state exceeds its size limit.");
            }
            File.Move(tempPath, _path, overwrite: true);
            return ProactiveCompanionStateWriteResult.Success;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException
                or JsonException)
        {
            return ProactiveCompanionStateWriteResult.Failure(
                "Proactive companion state could not be written atomically.");
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
            _gate.Release();
        }
    }

    internal static ProactiveCompanionState Normalize(ProactiveCompanionState state)
    {
        var fired = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var pair in state.LastFiredAtUtc)
        {
            fired[pair.Key] = pair.Value.ToUniversalTime();
        }
        var evaluated = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var pair in state.LastEvaluatedAtUtc)
        {
            evaluated[pair.Key] = pair.Value.ToUniversalTime();
        }
        return state with
        {
            LastProactiveAtUtc = state.LastProactiveAtUtc?.ToUniversalTime(),
            LastNormalConversationEndedAtUtc =
                state.LastNormalConversationEndedAtUtc?.ToUniversalTime(),
            ActiveSessionStartedAtUtc = state.ActiveSessionStartedAtUtc?.ToUniversalTime(),
            PendingDelivery = state.PendingDelivery is null
                ? null
                : state.PendingDelivery with
                {
                    ReservedAtUtc = state.PendingDelivery.ReservedAtUtc.ToUniversalTime(),
                },
            LastFiredAtUtc = fired,
            LastEvaluatedAtUtc = evaluated,
        };
    }

    private static void Validate(ProactiveCompanionState state)
    {
        if (state.ProactiveEpoch < 0)
        {
            throw new InvalidDataException("Proactive epoch is invalid.");
        }
        if (state.UnansweredCount is < 0 or > 2)
        {
            throw new InvalidDataException("Proactive unanswered count is invalid.");
        }
        if (state.LastProactiveScene is { Length: > MaximumSceneIdCharacters })
        {
            throw new InvalidDataException("Proactive scene identifier is too long.");
        }
        if (state.LastObservedIdleSeconds is { } idle
            && (!double.IsFinite(idle) || idle < 0))
        {
            throw new InvalidDataException("Proactive idle observation is invalid.");
        }
        ValidateScenes(state.LastFiredAtUtc, "cooldown");
        ValidateScenes(state.LastEvaluatedAtUtc, "evaluation backoff");
        if (state.PendingDelivery is { } pending
            && (string.IsNullOrWhiteSpace(pending.DeliveryId)
                || pending.DeliveryId.Length > MaximumSceneIdCharacters
                || string.IsNullOrWhiteSpace(pending.SceneId)
                || pending.SceneId.Length > MaximumSceneIdCharacters
                || pending.GenerationEpoch < 0))
        {
            throw new InvalidDataException("Proactive delivery reservation is invalid.");
        }
    }

    private static void ValidateScenes(
        IReadOnlyDictionary<string, DateTimeOffset>? values,
        string label)
    {
        if (values is null || values.Count > MaximumSceneEntries)
        {
            throw new InvalidDataException($"Proactive {label} state is invalid.");
        }
        foreach (var pair in values)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)
                || pair.Key.Length > MaximumSceneIdCharacters)
            {
                throw new InvalidDataException($"Proactive {label} scene identifier is invalid.");
            }
        }
    }

    private string? QuarantineCorruptFile()
    {
        var quarantinePath = _path
            + ".corrupt-"
            + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff")
            + "-"
            + Guid.NewGuid().ToString("N");
        try
        {
            File.Move(_path, quarantinePath, overwrite: false);
            return quarantinePath;
        }
        catch
        {
            return null;
        }
    }

    private sealed record StateFile(int Version, ProactiveCompanionState? State);
}

using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Automations;

public static class AutomationStateLimits
{
    public const int MaximumNotesCharacters = 32_768;
    public const int MaximumPromptNotesCharacters = 8_000;
    public const int MaximumEntries = 500;
    public const int MaximumTotalCharacters = 2 * 1024 * 1024;
    public const long MaximumFileBytes = 4L * 1024 * 1024;
}

public sealed record AutomationNotesReadResult(
    string Notes,
    DateTimeOffset? UpdatedUtc = null,
    string? Error = null)
{
    public bool Succeeded => string.IsNullOrWhiteSpace(Error);
}

public sealed record AutomationStateWriteResult(bool Succeeded, string? Error = null)
{
    public static AutomationStateWriteResult Success { get; } = new(true);

    public static AutomationStateWriteResult Failure(string error) =>
        new(false, string.IsNullOrWhiteSpace(error) ? "Automation state could not be saved." : error);
}

public interface IAutomationStateStore
{
    AutomationNotesReadResult ReadNotes(AutomationId id);

    AutomationStateWriteResult WriteNotes(AutomationId id, string notes);

    AutomationStateWriteResult DeleteAutomation(AutomationId id);
}

public sealed class AutomationJsonStateStore : IAutomationStateStore
{
    private const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, NotesEntry>? _entries;
    private string? _loadError;

    public AutomationJsonStateStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    public AutomationNotesReadResult ReadNotes(AutomationId id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_loadError is not null)
            {
                return new AutomationNotesReadResult(string.Empty, Error: _loadError);
            }
            return _entries!.TryGetValue(id.Value, out var entry)
                ? new AutomationNotesReadResult(entry.Notes, entry.UpdatedUtc)
                : new AutomationNotesReadResult(string.Empty);
        }
    }

    public AutomationStateWriteResult WriteNotes(AutomationId id, string notes)
    {
        notes ??= string.Empty;
        if (notes.Length > AutomationStateLimits.MaximumNotesCharacters)
        {
            return AutomationStateWriteResult.Failure(
                $"Notes exceed the {AutomationStateLimits.MaximumNotesCharacters:N0}-character limit.");
        }

        lock (_gate)
        {
            EnsureLoaded();
            if (_loadError is not null)
            {
                return AutomationStateWriteResult.Failure(_loadError);
            }

            var next = new Dictionary<string, NotesEntry>(_entries!, StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(notes))
            {
                next.Remove(id.Value);
            }
            else
            {
                if (!next.ContainsKey(id.Value)
                    && next.Count >= AutomationStateLimits.MaximumEntries)
                {
                    return AutomationStateWriteResult.Failure(
                        $"Automation state already contains the maximum {AutomationStateLimits.MaximumEntries:N0} entries.");
                }
                next[id.Value] = new NotesEntry(notes, DateTimeOffset.UtcNow);
            }

            var totalCharacters = next.Values.Sum(entry => entry.Notes.Length);
            if (totalCharacters > AutomationStateLimits.MaximumTotalCharacters)
            {
                return AutomationStateWriteResult.Failure(
                    $"Automation notes exceed the {AutomationStateLimits.MaximumTotalCharacters:N0}-character total limit.");
            }
            return Persist(next);
        }
    }

    public AutomationStateWriteResult DeleteAutomation(AutomationId id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_loadError is not null)
            {
                return AutomationStateWriteResult.Failure(_loadError);
            }
            if (!_entries!.ContainsKey(id.Value))
            {
                return AutomationStateWriteResult.Success;
            }
            var next = new Dictionary<string, NotesEntry>(_entries, StringComparer.Ordinal);
            next.Remove(id.Value);
            return Persist(next);
        }
    }

    private void EnsureLoaded()
    {
        if (_entries is not null || _loadError is not null)
        {
            return;
        }
        if (!File.Exists(_path))
        {
            _entries = new Dictionary<string, NotesEntry>(StringComparer.Ordinal);
            return;
        }

        try
        {
            var info = new FileInfo(_path);
            if (info.Length > AutomationStateLimits.MaximumFileBytes)
            {
                throw new InvalidDataException(
                    $"Automation state exceeds the {AutomationStateLimits.MaximumFileBytes:N0}-byte safety limit.");
            }
            var file = JsonSerializer.Deserialize<StateFile>(
                File.ReadAllText(_path, Encoding.UTF8),
                ReadOptions);
            if (file is null || file.Version != CurrentVersion)
            {
                throw new InvalidDataException("Automation state has an unsupported format version.");
            }

            var entries = new Dictionary<string, NotesEntry>(StringComparer.Ordinal);
            var sourceEntries = file.Entries ?? new Dictionary<string, NotesEntry>();
            if (sourceEntries.Count > AutomationStateLimits.MaximumEntries)
            {
                throw new InvalidDataException("Automation state contains too many entries.");
            }
            var totalCharacters = 0;
            foreach (var pair in sourceEntries)
            {
                if (string.IsNullOrWhiteSpace(pair.Key)
                    || pair.Value is null
                    || pair.Value.Notes.Length > AutomationStateLimits.MaximumNotesCharacters)
                {
                    throw new InvalidDataException("Automation state contains an invalid notes entry.");
                }
                totalCharacters = checked(totalCharacters + pair.Value.Notes.Length);
                if (totalCharacters > AutomationStateLimits.MaximumTotalCharacters)
                {
                    throw new InvalidDataException("Automation state notes exceed the total safety limit.");
                }
                entries[pair.Key] = pair.Value;
            }
            _entries = entries;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or InvalidDataException
                or OverflowException)
        {
            _loadError = "Persistent automation notes are unavailable because their local state file is unreadable or invalid.";
        }
    }

    private AutomationStateWriteResult Persist(Dictionary<string, NotesEntry> next)
    {
        var directory = Path.GetDirectoryName(_path);
        var tempPath = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }
            var json = JsonSerializer.Serialize(
                new StateFile(CurrentVersion, next),
                WriteOptions);
            if (Encoding.UTF8.GetByteCount(json) > AutomationStateLimits.MaximumFileBytes)
            {
                return AutomationStateWriteResult.Failure(
                    "Automation state exceeds its on-disk safety limit.");
            }
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, _path, overwrite: true);
            _entries = next;
            return AutomationStateWriteResult.Success;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
        {
            return AutomationStateWriteResult.Failure(
                "Persistent automation notes could not be written atomically.");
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
        }
    }

    private sealed record StateFile(
        int Version,
        Dictionary<string, NotesEntry>? Entries);

    private sealed record NotesEntry(string Notes, DateTimeOffset UpdatedUtc);
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Persona;

public interface IPersonaDeletionTombstoneStore
{
    bool IsDeleted(string personaId);

    bool TryMarkDeleted(string personaId, out string? error);

    bool TryClearDeleted(string personaId, out string? error);
}

public sealed class PersonaDeletionTombstoneStore : IPersonaDeletionTombstoneStore
{
    private const string TombstoneDirectoryName = ".deleted-personas";
    private const string LegacyMarkerFileName = "deleted-personas.json";
    private const long MaximumLegacyMarkerBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
    };

    private readonly object _gate = new();
    private readonly string _root;
    private readonly string _tombstoneDirectory;
    private readonly string _legacyMarkerPath;

    public PersonaDeletionTombstoneStore(string personaDirectory)
    {
        _root = Path.GetFullPath(
            string.IsNullOrWhiteSpace(personaDirectory) ? "personas" : personaDirectory);
        _tombstoneDirectory = Path.Combine(_root, TombstoneDirectoryName);
        _legacyMarkerPath = Path.Combine(_root, LegacyMarkerFileName);
    }

    public bool IsDeleted(string personaId)
    {
        var normalized = NormalizeId(personaId);
        if (normalized is null)
        {
            return false;
        }

        lock (_gate)
        {
            try
            {
                return File.Exists(MarkerPath(normalized))
                       || ReadLegacyIdsUnsafe().Contains(normalized);
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TryMarkDeleted(string personaId, out string? error)
    {
        error = null;
        var normalized = NormalizeId(personaId);
        if (normalized is null)
        {
            error = "Persona id is empty.";
            return false;
        }

        lock (_gate)
        {
            string? temporary = null;
            try
            {
                Directory.CreateDirectory(_tombstoneDirectory);
                var marker = MarkerPath(normalized);
                if (File.Exists(marker))
                {
                    return true;
                }

                temporary = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var stream = new FileStream(
                           temporary,
                           FileMode.CreateNew,
                           FileAccess.Write,
                           FileShare.None,
                           4096,
                           FileOptions.WriteThrough))
                using (var writer = new StreamWriter(
                           stream,
                           new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                           1024,
                           leaveOpen: true))
                {
                    writer.Write(normalized);
                    writer.Write('\n');
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporary, marker, overwrite: true);
                temporary = null;
                return true;
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or NotSupportedException)
            {
                error = $"Deletion marker could not be persisted ({exception.GetType().Name}).";
                return false;
            }
            finally
            {
                if (temporary is not null)
                {
                    try { File.Delete(temporary); } catch { }
                }
            }
        }
    }

    public bool TryClearDeleted(string personaId, out string? error)
    {
        error = null;
        var normalized = NormalizeId(personaId);
        if (normalized is null)
        {
            error = "Persona id is empty.";
            return false;
        }

        lock (_gate)
        {
            try
            {
                var marker = MarkerPath(normalized);
                if (File.Exists(marker))
                {
                    File.Delete(marker);
                }

                var legacy = ReadLegacyIdsUnsafe();
                if (legacy.Remove(normalized))
                {
                    WriteLegacyIdsUnsafe(legacy);
                }

                return !File.Exists(marker) && !ReadLegacyIdsUnsafe().Contains(normalized);
            }
            catch (Exception exception) when (
                exception is IOException
                    or UnauthorizedAccessException
                    or NotSupportedException
                    or JsonException)
            {
                error = $"Deletion marker could not be cleared ({exception.GetType().Name}).";
                return false;
            }
        }
    }

    private HashSet<string> ReadLegacyIdsUnsafe()
    {
        if (!File.Exists(_legacyMarkerPath))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var info = new FileInfo(_legacyMarkerPath);
        if (info.Length <= 0 || info.Length > MaximumLegacyMarkerBytes)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var values = JsonSerializer.Deserialize<string[]>(File.ReadAllText(_legacyMarkerPath))
                     ?? [];
        return values
            .Select(NormalizeId)
            .Where(static id => id is not null)
            .Select(static id => id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private void WriteLegacyIdsUnsafe(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0)
        {
            File.Delete(_legacyMarkerPath);
            return;
        }

        Directory.CreateDirectory(_root);
        var temporary = _legacyMarkerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(
                    ids.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                    Json),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporary, _legacyMarkerPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); } catch { }
        }
    }

    private string MarkerPath(string normalizedPersonaId)
    {
        var identity = normalizedPersonaId
            .Normalize(NormalizationForm.FormC)
            .ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(_tombstoneDirectory, hash + ".deleted");
    }

    private static string? NormalizeId(string? personaId)
        => string.IsNullOrWhiteSpace(personaId) ? null : personaId.Trim();
}

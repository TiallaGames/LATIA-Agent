using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using LLATIA.Agent.Config;
using LLATIA.Observability;

namespace LLATIA.Services.Diagnostics;

public sealed record SanitizedCrashRecord(
    string SchemaVersion,
    long Sequence,
    DateTimeOffset TimestampUtc,
    string ErrorType,
    string ErrorHash,
    string Frame,
    string TraceId,
    string SpanId);

public sealed class SanitizedCrashRingStore
{
    public const string SchemaVersion = "llatia.crash-ring.v1";
    private const int MaximumRecords = 64;
    private const int MaximumFileBytes = 128 * 1024;
    private readonly object _gate = new();
    private readonly string _path;
    private readonly Queue<SanitizedCrashRecord> _records = new();
    private readonly TelemetryRedactor _redactor = new();
    private long _sequence;

    public SanitizedCrashRingStore(AgentHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        _path = Path.Combine(home.Directory, "diagnostics", "crash-ring.json");
        LoadExisting();
    }

    public SanitizedCrashRecord Append(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var attributes = _redactor.SafeException(exception, "desktop");
        var record = new SanitizedCrashRecord(
            SchemaVersion,
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.UtcNow,
            ReadString(attributes, "error.type"),
            ReadString(attributes, "error.hash"),
            ReadString(attributes, "error.frame"),
            SanitizeTraceId(Activity.Current?.TraceId.ToHexString(), 32),
            SanitizeTraceId(Activity.Current?.SpanId.ToHexString(), 16));

        lock (_gate)
        {
            _records.Enqueue(record);
            TrimUnsafe();
            TryPersistUnsafe();
        }
        return record;
    }

    public IReadOnlyList<SanitizedCrashRecord> Snapshot()
    {
        lock (_gate)
        {
            return _records.ToArray();
        }
    }

    private void LoadExisting()
    {
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaximumFileBytes)
            {
                return;
            }

            var bytes = File.ReadAllBytes(_path);
            var stored = JsonSerializer.Deserialize<SanitizedCrashRecord[]>(bytes)
                         ?? Array.Empty<SanitizedCrashRecord>();
            foreach (var candidate in stored.TakeLast(MaximumRecords))
            {
                if (TryValidate(candidate, out var safe))
                {
                    _records.Enqueue(safe);
                    _sequence = Math.Max(_sequence, safe.Sequence);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _records.Clear();
            _sequence = 0;
        }
    }

    private bool TryValidate(SanitizedCrashRecord candidate, out SanitizedCrashRecord safe)
    {
        safe = default!;
        if (candidate is null
            || !string.Equals(candidate.SchemaVersion, SchemaVersion, StringComparison.Ordinal)
            || candidate.Sequence <= 0
            || candidate.TimestampUtc == default)
        {
            return false;
        }

        var sanitized = _redactor.Sanitize(new Dictionary<string, object?>
        {
            ["error.type"] = candidate.ErrorType,
            ["error.hash"] = candidate.ErrorHash,
            ["error.frame"] = candidate.Frame,
        }).Attributes;
        var type = ReadString(sanitized, "error.type");
        var hash = ReadString(sanitized, "error.hash");
        var frame = ReadString(sanitized, "error.frame");
        if (!string.Equals(type, candidate.ErrorType, StringComparison.Ordinal)
            || !string.Equals(hash, candidate.ErrorHash, StringComparison.Ordinal)
            || !string.Equals(frame, candidate.Frame, StringComparison.Ordinal)
            || !TelemetryRedactor.IsSafeSerialized(type + hash + frame))
        {
            return false;
        }

        safe = candidate with
        {
            TimestampUtc = candidate.TimestampUtc.ToUniversalTime(),
            TraceId = SanitizeTraceId(candidate.TraceId, 32),
            SpanId = SanitizeTraceId(candidate.SpanId, 16),
        };
        return true;
    }

    private void TryPersistUnsafe()
    {
        var directory = Path.GetDirectoryName(_path)!;
        var temporaryPath = Path.Combine(directory, ".crash-ring-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(directory);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(_records.ToArray());
            if (bytes.Length > MaximumFileBytes)
            {
                return;
            }

            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       16 * 1024,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch
            {
            }
        }
    }

    private void TrimUnsafe()
    {
        while (_records.Count > MaximumRecords)
        {
            _records.Dequeue();
        }
    }

    private static string ReadString(IEnumerable<TelemetryAttribute> attributes, string key)
        => attributes.FirstOrDefault(attribute => string.Equals(attribute.Key, key, StringComparison.Ordinal))
            ?.StringValue ?? string.Empty;

    private static string SanitizeTraceId(string? value, int expectedLength)
    {
        var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized.Length == expectedLength && HexPattern.IsMatch(normalized)
            ? normalized
            : string.Empty;
    }

    private static readonly Regex HexPattern = new(
        "^[a-f0-9]+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
}

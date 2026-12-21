
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LLATIA.Agent.Skills;

public sealed record SkillManageRequest
{
    public required string Action { get; init; }

    public required string Name { get; init; }

    public string? Content { get; init; }

    public string? Category { get; init; }

    public string? FilePath { get; init; }

    public string? FileContent { get; init; }

    public string? OldString { get; init; }

    public string? NewString { get; init; }

    public bool ReplaceAll { get; init; }

    public string? AbsorbedInto { get; init; }

    public IReadOnlyList<SkillManageOperation>? Operations { get; init; }
}

public sealed record SkillManageOperation
{
    public required string Action { get; init; }

    public required string Name { get; init; }

    public string? Content { get; init; }

    public string? Category { get; init; }

    public string? FilePath { get; init; }

    public string? FileContent { get; init; }

    public string? OldString { get; init; }

    public string? NewString { get; init; }

    public bool ReplaceAll { get; init; }

    public string? AbsorbedInto { get; init; }

    public SkillManageRequest ToRequest()
        => new()
        {
            Action = Action,
            Name = Name,
            Content = Content,
            Category = Category,
            FilePath = FilePath,
            FileContent = FileContent,
            OldString = OldString,
            NewString = NewString,
            ReplaceAll = ReplaceAll,
            AbsorbedInto = AbsorbedInto,
        };
}

public sealed record SkillPendingWrite(
    string Id,
    string Subsystem,
    string Action,
    string Summary,
    string Origin,
    DateTimeOffset CreatedAt,
    SkillManageRequest Payload);

public sealed partial class SkillApprovalQueue
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();

    public SkillApprovalQueue(string agentHomeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentHomeDirectory);
        PendingDirectory = Path.Combine(
            Path.GetFullPath(agentHomeDirectory),
            "pending",
            "skills");
    }

    public string PendingDirectory { get; }

    public SkillPendingWrite Stage(
        SkillManageRequest payload,
        string summary,
        string origin = "foreground")
    {
        ArgumentNullException.ThrowIfNull(payload);
        var record = new SkillPendingWrite(
            Guid.NewGuid().ToString("N")[..8],
            "skills",
            payload.Action,
            (summary ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(origin) ? "foreground" : origin.Trim(),
            DateTimeOffset.UtcNow,
            payload);
        var json = JsonSerializer.Serialize(record, JsonOptions);

        lock (_gate)
        {
            WriteAtomic(PathFor(record.Id), json);
        }

        return record;
    }

    public IReadOnlyList<SkillPendingWrite> Pending()
    {
        lock (_gate)
        {
            if (!Directory.Exists(PendingDirectory))
            {
                return [];
            }

            var result = new List<SkillPendingWrite>();
            foreach (var path in Directory.EnumerateFiles(PendingDirectory, "*.json")
                         .Order(StringComparer.Ordinal))
            {
                try
                {
                    var record = JsonSerializer.Deserialize<SkillPendingWrite>(
                        File.ReadAllText(path, Encoding.UTF8),
                        JsonOptions);
                    if (record is not null
                        && ValidIdRegex().IsMatch(record.Id)
                        && string.Equals(record.Subsystem, "skills", StringComparison.Ordinal))
                    {
                        result.Add(record);
                    }
                }
                catch (JsonException)
                {
                }
                catch (IOException)
                {
                }
            }

            return result
                .OrderBy(record => record.CreatedAt)
                .ThenBy(record => record.Id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public SkillPendingWrite? Get(string pendingId)
    {
        if (!IsValidId(pendingId))
        {
            return null;
        }

        lock (_gate)
        {
            var path = PathFor(pendingId);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var record = JsonSerializer.Deserialize<SkillPendingWrite>(
                    File.ReadAllText(path, Encoding.UTF8),
                    JsonOptions);
                return record is not null
                       && string.Equals(record.Id, pendingId, StringComparison.Ordinal)
                       && string.Equals(record.Subsystem, "skills", StringComparison.Ordinal)
                    ? record
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    public bool Reject(string pendingId)
    {
        if (!IsValidId(pendingId))
        {
            return false;
        }

        lock (_gate)
        {
            var path = PathFor(pendingId);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
    }

    private string PathFor(string pendingId)
    {
        if (!IsValidId(pendingId))
        {
            throw new ArgumentException("Pending ids must contain exactly eight hexadecimal characters.", nameof(pendingId));
        }

        return Path.Combine(PendingDirectory, pendingId + ".json");
    }

    private static bool IsValidId(string? pendingId)
        => !string.IsNullOrWhiteSpace(pendingId) && ValidIdRegex().IsMatch(pendingId);

    private static void WriteAtomic(string path, string content)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("The path must have a parent directory.", nameof(path));
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    [GeneratedRegex("^[0-9a-f]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidIdRegex();
}

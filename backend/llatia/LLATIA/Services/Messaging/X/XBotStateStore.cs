using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Messaging.X;

internal sealed class XBotStateStore
{
    private const long MaximumStateBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    public XBotStateStore(AgentHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        StatePath = Path.Combine(home.Directory, "messaging", "x-state.json");
    }

    public string StatePath { get; }

    public async Task<XBotState> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(StatePath))
        {
            return new XBotState();
        }

        try
        {
            if (new FileInfo(StatePath).Length > MaximumStateBytes)
            {
                throw new XBotStateException("X Bot state exceeded the safety limit.");
            }

            var json = await File.ReadAllTextAsync(StatePath, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
            var state = JsonSerializer.Deserialize<XBotState>(json, JsonOptions)
                ?? throw new XBotStateException("X Bot state file was empty.");
            state.Validate();
            return state;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new XBotStateException("X Bot state could not be loaded safely.", exception);
        }
    }

    public async Task SaveAsync(XBotState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        var directory = Path.GetDirectoryName(StatePath)
            ?? throw new XBotStateException("X Bot state path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporary = StatePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                temporary,
                JsonSerializer.Serialize(state, JsonOptions),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, StatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}

internal sealed class XBotState
{
    private const int MaximumProcessedIds = 2_048;
    private const int MaximumOptedOutUsers = 10_000;

    public int Version { get; set; } = 1;
    public bool Initialized { get; set; }
    public string? SinceId { get; set; }
    public List<string> ProcessedIds { get; set; } = [];
    public HashSet<string> OptedOutUserIds { get; set; } = new(StringComparer.Ordinal);

    public bool IsProcessed(string postId) => ProcessedIds.Contains(postId, StringComparer.Ordinal);

    public void MarkProcessed(string postId)
    {
        if (IsProcessed(postId))
        {
            return;
        }

        ProcessedIds.Add(postId);
        if (ProcessedIds.Count > MaximumProcessedIds)
        {
            ProcessedIds.RemoveRange(0, ProcessedIds.Count - MaximumProcessedIds);
        }
    }

    public void AdvanceCursor(string postId)
    {
        if (string.IsNullOrWhiteSpace(SinceId)
            || XPostIdComparer.Instance.Compare(postId, SinceId) > 0)
        {
            SinceId = postId;
        }
    }

    public void OptOut(string userId) => OptedOutUserIds.Add(userId);

    public void Validate()
    {
        if (Version != 1
            || ProcessedIds is null
            || OptedOutUserIds is null
            || ProcessedIds.Count > MaximumProcessedIds
            || OptedOutUserIds.Count > MaximumOptedOutUsers)
        {
            throw new XBotStateException("X Bot state schema or bounds are invalid.");
        }
    }
}

internal sealed class XPostIdComparer : IComparer<string>
{
    public static XPostIdComparer Instance { get; } = new();

    public int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        if (left is null)
        {
            return -1;
        }

        if (right is null)
        {
            return 1;
        }

        if (ulong.TryParse(left, out var leftNumber) && ulong.TryParse(right, out var rightNumber))
        {
            return leftNumber.CompareTo(rightNumber);
        }

        var length = left.Length.CompareTo(right.Length);
        return length != 0 ? length : string.CompareOrdinal(left, right);
    }
}

internal sealed class XBotStateException : Exception
{
    public XBotStateException(string message)
        : base(message)
    {
    }

    public XBotStateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

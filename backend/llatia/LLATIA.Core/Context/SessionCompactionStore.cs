
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.Core.Context;

public sealed class InMemorySessionCompactionStore : ISessionCompactionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SessionCompaction> _byConv = new(StringComparer.OrdinalIgnoreCase);

    public SessionCompaction? Get(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;
        lock (_gate) return _byConv.TryGetValue(conversationId, out var c) ? c : null;
    }

    public void Save(SessionCompaction compaction)
    {
        if (compaction is null || string.IsNullOrWhiteSpace(compaction.ConversationId)) return;
        lock (_gate) _byConv[compaction.ConversationId] = compaction;
    }

    public void Remove(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        lock (_gate) _byConv.Remove(conversationId);
    }

    public IReadOnlyList<SessionCompaction> Recent(int max = 50)
    {
        lock (_gate)
            return _byConv.Values.OrderByDescending(c => c.CreatedUtc).Take(Math.Max(1, max)).ToList();
    }
}

public sealed class SessionCompactionStore : ISessionCompactionStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly int _maxConversations;
    private readonly Dictionary<string, SessionCompaction> _byConv = new(StringComparer.OrdinalIgnoreCase);

    public SessionCompactionStore(string directory, int maxConversations = 500)
    {
        _directory = string.IsNullOrWhiteSpace(directory) ? "compaction" : Path.GetFullPath(directory);
        _maxConversations = Math.Max(16, maxConversations);
        TryLoadAll();
    }

    public SessionCompaction? Get(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return null;
        lock (_gate) return _byConv.TryGetValue(conversationId, out var c) ? c : null;
    }

    public void Save(SessionCompaction compaction)
    {
        if (compaction is null || string.IsNullOrWhiteSpace(compaction.ConversationId)) return;
        var safe = SafeId(compaction.ConversationId);
        if (safe is null) return;
        lock (_gate)
        {
            _byConv[compaction.ConversationId] = compaction;
            try
            {
                Directory.CreateDirectory(_directory);
                var path = Path.Combine(_directory, safe + ".json");
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(compaction, Json));
                File.Move(tmp, path, overwrite: true);
            }
            catch {                                                                          }
            Prune();
        }
    }

    public void Remove(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        var safe = SafeId(conversationId);
        lock (_gate)
        {
            _byConv.Remove(conversationId);
            if (safe is null) return;
            try
            {
                var path = Path.Combine(_directory, safe + ".json");
                if (File.Exists(path)) File.Delete(path);
            }
            catch {                   }
        }
    }

    public IReadOnlyList<SessionCompaction> Recent(int max = 50)
    {
        lock (_gate)
            return _byConv.Values.OrderByDescending(c => c.CreatedUtc).Take(Math.Max(1, max)).ToList();
    }


    private void TryLoadAll()
    {
        try
        {
            if (!Directory.Exists(_directory)) return;
            foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
            {
                try
                {
                    var c = JsonSerializer.Deserialize<SessionCompaction>(File.ReadAllText(file), Json);
                    if (c is not null && !string.IsNullOrWhiteSpace(c.ConversationId))
                        _byConv[c.ConversationId] = c;
                }
                catch {                                                  }
            }
        }
        catch {                                                     }
    }

    private void Prune()
    {
        if (_byConv.Count <= _maxConversations) return;
        foreach (var stale in _byConv.Values.OrderByDescending(c => c.CreatedUtc).Skip(_maxConversations).ToList())
        {
            _byConv.Remove(stale.ConversationId);
            try
            {
                var safe = SafeId(stale.ConversationId);
                if (safe is null) continue;
                var path = Path.Combine(_directory, safe + ".json");
                if (File.Exists(path)) File.Delete(path);
            }
            catch {                   }
        }
    }

    private static string? SafeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var s = id.Trim();
        if (s.Length > 80) s = s[..80];
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                return "c-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(id)))[..24].ToLowerInvariant();
        return s;
    }
}

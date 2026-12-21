
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Plugins;

public sealed record PluginIndexEntry(string Id, bool Enabled, AgentPluginSourceKind SourceKind, string SourceLocation)
{
    public DateTimeOffset InstalledUtc { get; init; } = DateTimeOffset.UtcNow;
    public string ApprovedPermissionFingerprint { get; init; } = "";
    public string ApprovedPackageDigestSha256 { get; init; } = "";
    public string? ManagedPath { get; init; }
    public string? RollbackPath { get; init; }
    public string? RollbackVersion { get; init; }
    public bool Quarantined { get; init; }
    public string? QuarantineReason { get; init; }
}

public sealed class PluginRegistryStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };
    private const int MaxAudit = 200;

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, PluginIndexEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AgentPluginAuditEntry> _audit = new();

    public PluginRegistryStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();
    }

    public IReadOnlyList<PluginIndexEntry> Entries() { lock (_gate) return _entries.Values.ToArray(); }
    public PluginIndexEntry? Get(string id) { lock (_gate) return _entries.TryGetValue(id, out var e) ? e : null; }
    public IReadOnlyList<AgentPluginAuditEntry> Audit(int max = 100)
    {
        lock (_gate) return _audit.AsEnumerable().Reverse().Take(Math.Max(1, max)).ToArray();
    }

    public void Upsert(PluginIndexEntry entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.Id)) return;
        lock (_gate) { _entries[entry.Id] = entry; Save(); }
    }

    public void SetEnabled(string id, bool enabled)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var e)) return;
            _entries[id] = e with { Enabled = enabled };
            Save();
        }
    }

    public void SetAuthorization(string id, string fingerprint, string packageDigestSha256)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            _entries[id] = entry with
            {
                ApprovedPermissionFingerprint = fingerprint ?? "",
                ApprovedPackageDigestSha256 = packageDigestSha256 ?? "",
            };
            Save();
        }
    }

    public void SetRollback(string id, string? path, string? version)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            _entries[id] = entry with { RollbackPath = path, RollbackVersion = version };
            Save();
        }
    }

    public void SetQuarantine(string id, bool quarantined, string? reason)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            _entries[id] = entry with
            {
                Quarantined = quarantined,
                QuarantineReason = quarantined ? reason : null,
                Enabled = quarantined ? false : entry.Enabled,
            };
            Save();
        }
    }

    public void Remove(string id)
    {
        lock (_gate) { if (_entries.Remove(id)) Save(); }
    }

    public void AppendAudit(AgentPluginAuditEntry entry)
    {
        if (entry is null) return;
        lock (_gate)
        {
            _audit.Add(entry);
            if (_audit.Count > MaxAudit) _audit.RemoveRange(0, _audit.Count - MaxAudit);
            Save();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(_path), ReadOpts);
            if (dto is null) return;
            foreach (var e in dto.Plugins ?? new List<EntryDto>())
            {
                var id = AgentPluginId.From(e.Id);
                if (id.IsEmpty) continue;
                _entries[id.Value] = new PluginIndexEntry(id.Value, e.Enabled,
                    Enum.TryParse<AgentPluginSourceKind>(e.SourceKind, true, out var k) ? k : AgentPluginSourceKind.LocalFolder,
                    e.SourceLocation ?? "")
                {
                    InstalledUtc = e.InstalledUtc == default ? DateTimeOffset.UtcNow : e.InstalledUtc,
                    ApprovedPermissionFingerprint = e.ApprovedPermissionFingerprint ?? "",
                    ApprovedPackageDigestSha256 = e.ApprovedPackageDigestSha256 ?? "",
                    ManagedPath = e.ManagedPath,
                    RollbackPath = e.RollbackPath,
                    RollbackVersion = e.RollbackVersion,
                    Quarantined = e.Quarantined,
                    QuarantineReason = e.QuarantineReason,
                };
            }
            foreach (var a in dto.Audit ?? new List<AuditDto>())
                if (!string.IsNullOrWhiteSpace(a.PluginId))
                    _audit.Add(new AgentPluginAuditEntry(a.PluginId!, a.Action ?? "", a.Outcome ?? "", a.Note) { TimeUtc = a.TimeUtc });
            if (_audit.Count > MaxAudit) _audit.RemoveRange(0, _audit.Count - MaxAudit);
        }
        catch {                                              }
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = new FileDto
            {
                Plugins = _entries.Values.Select(e => new EntryDto
                {
                    Id = e.Id,
                    Enabled = e.Enabled,
                    SourceKind = e.SourceKind.ToString(),
                    SourceLocation = e.SourceLocation,
                    InstalledUtc = e.InstalledUtc,
                    ApprovedPermissionFingerprint = e.ApprovedPermissionFingerprint,
                    ApprovedPackageDigestSha256 = e.ApprovedPackageDigestSha256,
                    ManagedPath = e.ManagedPath,
                    RollbackPath = e.RollbackPath,
                    RollbackVersion = e.RollbackVersion,
                    Quarantined = e.Quarantined,
                    QuarantineReason = e.QuarantineReason,
                }).ToList(),
                Audit = _audit.Select(a => new AuditDto { PluginId = a.PluginId, Action = a.Action, Outcome = a.Outcome, Note = a.Note, TimeUtc = a.TimeUtc }).ToList()
            };
            File.WriteAllText(_path, JsonSerializer.Serialize(dto, WriteOpts), new UTF8Encoding(false));
        }
        catch {                   }
    }

    private sealed class FileDto { public List<EntryDto>? Plugins { get; set; } public List<AuditDto>? Audit { get; set; } }
    private sealed class EntryDto
    {
        public string? Id { get; set; }
        public bool Enabled { get; set; }
        public string? SourceKind { get; set; }
        public string? SourceLocation { get; set; }
        public DateTimeOffset InstalledUtc { get; set; }
        public string? ApprovedPermissionFingerprint { get; set; }
        public string? ApprovedPackageDigestSha256 { get; set; }
        public string? ManagedPath { get; set; }
        public string? RollbackPath { get; set; }
        public string? RollbackVersion { get; set; }
        public bool Quarantined { get; set; }
        public string? QuarantineReason { get; set; }
    }
    private sealed class AuditDto
    {
        public string? PluginId { get; set; }
        public string? Action { get; set; }
        public string? Outcome { get; set; }
        public string? Note { get; set; }
        public DateTimeOffset TimeUtc { get; set; }
    }
}


using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Ai.Providers;

public sealed class AiProviderEndpointStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, AiProviderEndpoint> _endpoints = new(StringComparer.OrdinalIgnoreCase);

    public AiProviderEndpointStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();
    }

    public IReadOnlyList<AiProviderEndpoint> All
    {
        get { lock (_gate) return _endpoints.Values.OrderBy(e => e.Id.Value, StringComparer.Ordinal).ToArray(); }
    }

    public AiProviderEndpoint? Get(AiProviderId id)
    {
        lock (_gate) return _endpoints.TryGetValue(id.Value, out var e) ? e : null;
    }

    public void Set(AiProviderEndpoint endpoint)
    {
        if (endpoint.Id.IsEmpty) return;
        lock (_gate) { _endpoints[endpoint.Id.Value] = endpoint; Save(); }
    }

    public bool Remove(AiProviderId id)
    {
        lock (_gate) { var removed = _endpoints.Remove(id.Value); if (removed) Save(); return removed; }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var dtos = JsonSerializer.Deserialize<List<EndpointDto>>(File.ReadAllText(_path), ReadOpts);
            foreach (var d in dtos ?? new List<EndpointDto>())
            {
                var id = AiProviderId.From(d.Id);
                if (id.IsEmpty) continue;
                if (!Enum.TryParse<AiProviderKind>(d.Kind ?? "", ignoreCase: true, out var kind)) kind = AiProviderKind.OpenAiCompatible;
                var caps = AiProviderCapabilities.None;
                foreach (var c in (d.CapabilityOverrides ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (Enum.TryParse<AiProviderCapabilities>(c, ignoreCase: true, out var cap)) caps |= cap;
                _endpoints[id.Value] = new AiProviderEndpoint
                {
                    Id = id,
                    Kind = kind,
                    DisplayName = d.DisplayName ?? "",
                    BaseUrl = d.BaseUrl ?? "",
                    ModelId = d.ModelId ?? "",
                    ApiKeyRef = d.ApiKeyRef ?? "",
                    Enabled = d.Enabled ?? false,
                    TimeoutSeconds = d.TimeoutSeconds ?? 120,
                    MaxRetries = d.MaxRetries ?? 0,
                    CapabilityOverrides = caps,
                    DefaultRouteKinds = d.DefaultRouteKinds?.ToArray() ?? Array.Empty<string>(),
                    AllowAsCloudFallback = d.AllowAsCloudFallback ?? false,
                };
            }
        }
        catch {                                           }
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dtos = _endpoints.Values.Select(EndpointDto.From).OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
            File.WriteAllText(_path, JsonSerializer.Serialize(dtos, WriteOpts), new UTF8Encoding(false));
        }
        catch {                   }
    }

    private sealed class EndpointDto
    {
        public string? Id { get; set; }
        public string? Kind { get; set; }
        public string? DisplayName { get; set; }
        public string? BaseUrl { get; set; }
        public string? ModelId { get; set; }
        public string? ApiKeyRef { get; set; }
        public bool? Enabled { get; set; }
        public int? TimeoutSeconds { get; set; }
        public int? MaxRetries { get; set; }
        public string? CapabilityOverrides { get; set; }
        public List<string>? DefaultRouteKinds { get; set; }
        public bool? AllowAsCloudFallback { get; set; }

        public static EndpointDto From(AiProviderEndpoint e) => new()
        {
            Id = e.Id.Value,
            Kind = e.Kind.ToString(),
            DisplayName = e.DisplayName,
            BaseUrl = e.BaseUrl,
            ModelId = e.ModelId,
            ApiKeyRef = e.ApiKeyRef,
            Enabled = e.Enabled,
            TimeoutSeconds = e.TimeoutSeconds,
            MaxRetries = e.MaxRetries,
            CapabilityOverrides = e.CapabilityOverrides == AiProviderCapabilities.None ? "" : e.CapabilityOverrides.ToString(),
            DefaultRouteKinds = e.DefaultRouteKinds.ToList(),
            AllowAsCloudFallback = e.AllowAsCloudFallback,
        };
    }
}

public sealed class AiProviderKeyStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LLATIA.AiProviderKeys.v1");
    private readonly string _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
    private readonly bool _persistent;

    public AiProviderKeyStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _persistent = LLATIA.Core.Identity.PlatformProtectedData.IsSupported;
        Load();
    }

    public bool IsPersistent => _persistent;

    public bool Has(string keyRef) { lock (_gate) return !string.IsNullOrEmpty(keyRef) && _keys.ContainsKey(keyRef); }

    public string? Get(string keyRef)
    {
        lock (_gate) return !string.IsNullOrEmpty(keyRef) && _keys.TryGetValue(keyRef, out var k) ? k : null;
    }

    public void Set(string keyRef, string? key)
    {
        if (string.IsNullOrEmpty(keyRef)) return;
        lock (_gate)
        {
            if (string.IsNullOrEmpty(key)) _keys.Remove(keyRef);
            else _keys[keyRef] = key;
            Save();
        }
    }

    public void Remove(string keyRef) => Set(keyRef, null);

    private void Load()
    {
        if (!_persistent) return;
        try
        {
            if (!File.Exists(_path)) return;
            var cipher = File.ReadAllBytes(_path);
            var plain = LLATIA.Core.Identity.PlatformProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(plain));
            if (map is null) return;
            foreach (var kv in map) _keys[kv.Key] = kv.Value;
        }
        catch {                                                                       }
    }

    private void Save()
    {
        if (!_persistent) return;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_keys));
            var cipher = LLATIA.Core.Identity.PlatformProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_path, cipher);
        }
        catch {                   }
    }
}

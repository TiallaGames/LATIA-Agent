
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Ai.Routing;

public sealed class ModelRoutePolicyStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private ModelRoutePolicy _policy = ModelRoutePolicy.Default.Normalized();

    public ModelRoutePolicyStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();
    }

    public ModelRoutePolicy Get() { lock (_gate) return _policy; }

    public void Set(ModelRoutePolicy policy)
    {
        lock (_gate) { _policy = (policy ?? ModelRoutePolicy.Default).Normalized(); Save(); }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var dto = JsonSerializer.Deserialize<PolicyDto>(File.ReadAllText(_path), ReadOpts);
            if (dto is not null) _policy = dto.ToPolicy().Normalized();
        }
        catch {                                           }
    }

    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, JsonSerializer.Serialize(PolicyDto.From(_policy), WriteOpts), new UTF8Encoding(false));
        }
        catch {                   }
    }

    private sealed class ProfileDto
    {
        public string? Kind { get; set; }
        public string? PreferredEndpointId { get; set; }
        public string? RequiredCapabilities { get; set; }
    }

    private sealed class PolicyDto
    {
        public bool Enabled { get; set; }
        public string? DefaultLocalEndpointId { get; set; }
        public string? DefaultCloudEndpointId { get; set; }
        public string? SmallFastEndpointId { get; set; }
        public string? EmbeddingEndpointId { get; set; }
        public List<ProfileDto>? Profiles { get; set; }
        public List<string>? FallbackOrder { get; set; }
        public bool AllowCloudFallback { get; set; }
        public bool RequireLocalOnly { get; set; }
        public string? LatencyPreference { get; set; }
        public string? Objective { get; set; }
        public decimal? CostCapUsd { get; set; }
        public int DeadlineMilliseconds { get; set; } = 30_000;
        public int MaxConcurrentLocalRequests { get; set; } = 1;
        public int MaxWarmLocalModels { get; set; } = 1;

        public ModelRoutePolicy ToPolicy()
        {
            Enum.TryParse<ModelLatencyPreference>(LatencyPreference ?? "", ignoreCase: true, out var lat);
            Enum.TryParse<ModelRoutingObjective>(Objective ?? "", ignoreCase: true, out var objective);
            var profiles = new List<ModelRouteProfile>();
            foreach (var p in Profiles ?? new List<ProfileDto>())
            {
                if (!Enum.TryParse<ModelRouteKind>(p.Kind ?? "", ignoreCase: true, out var kind)) continue;
                var caps = ModelCapability.None;
                foreach (var c in (p.RequiredCapabilities ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (Enum.TryParse<ModelCapability>(c, ignoreCase: true, out var cap)) caps |= cap;
                profiles.Add(new ModelRouteProfile { Kind = kind, PreferredEndpointId = p.PreferredEndpointId, RequiredCapabilities = caps });
            }
            return new ModelRoutePolicy
            {
                Enabled = Enabled,
                DefaultLocalEndpointId = DefaultLocalEndpointId ?? ModelEndpointIds.LocalChat,
                DefaultCloudEndpointId = DefaultCloudEndpointId ?? "",
                SmallFastEndpointId = SmallFastEndpointId ?? "",
                EmbeddingEndpointId = EmbeddingEndpointId ?? ModelEndpointIds.EmbeddingLocal,
                Profiles = profiles,
                FallbackOrder = FallbackOrder?.ToArray() ?? Array.Empty<string>(),
                AllowCloudFallback = AllowCloudFallback,
                RequireLocalOnly = RequireLocalOnly,
                LatencyPreference = lat,
                Objective = objective,
                CostCapUsd = CostCapUsd,
                DeadlineMilliseconds = DeadlineMilliseconds,
                MaxConcurrentLocalRequests = MaxConcurrentLocalRequests,
                MaxWarmLocalModels = MaxWarmLocalModels,
            };
        }

        public static PolicyDto From(ModelRoutePolicy p) => new()
        {
            Enabled = p.Enabled,
            DefaultLocalEndpointId = p.DefaultLocalEndpointId,
            DefaultCloudEndpointId = p.DefaultCloudEndpointId,
            SmallFastEndpointId = p.SmallFastEndpointId,
            EmbeddingEndpointId = p.EmbeddingEndpointId,
            Profiles = p.Profiles.Select(x => new ProfileDto
            {
                Kind = x.Kind.ToString(),
                PreferredEndpointId = x.PreferredEndpointId,
                RequiredCapabilities = x.RequiredCapabilities == ModelCapability.None ? "" : x.RequiredCapabilities.ToString(),
            }).ToList(),
            FallbackOrder = p.FallbackOrder.ToList(),
            AllowCloudFallback = p.AllowCloudFallback,
            RequireLocalOnly = p.RequireLocalOnly,
            LatencyPreference = p.LatencyPreference.ToString(),
            Objective = p.Objective.ToString(),
            CostCapUsd = p.CostCapUsd,
            DeadlineMilliseconds = p.DeadlineMilliseconds,
            MaxConcurrentLocalRequests = p.MaxConcurrentLocalRequests,
            MaxWarmLocalModels = p.MaxWarmLocalModels,
        };
    }
}

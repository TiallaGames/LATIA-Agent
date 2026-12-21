
using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Ai.Scheduling;

public sealed class InferenceSchedulerPolicyStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private InferenceQueuePolicy _policy = InferenceQueuePolicy.Default.Normalized();

    public InferenceSchedulerPolicyStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();
    }

    public InferenceQueuePolicy Get() { lock (_gate) return _policy; }

    public void Set(InferenceQueuePolicy policy)
    {
        lock (_gate) { _policy = (policy ?? InferenceQueuePolicy.Default).Normalized(); Save(); }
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

    private sealed class PolicyDto
    {
        public bool Enabled { get; set; } = true;
        public int MaxActiveLocalGeneration { get; set; } = 1;
        public int MaxActiveFreshContexts { get; set; } = 4;
        public int MaxActiveCloud { get; set; } = 2;
        public int MaxActiveEmbedding { get; set; } = 1;
        public int MaxQueuedPerClient { get; set; } = 8;
        public int MaxQueuedTotal { get; set; } = 32;
        public int DefaultTimeoutSeconds { get; set; } = 300;

        public InferenceQueuePolicy ToPolicy() => new()
        {
            Enabled = Enabled,
            MaxActiveLocalGeneration = MaxActiveLocalGeneration,
            MaxActiveFreshContexts = MaxActiveFreshContexts,
            MaxActiveCloud = MaxActiveCloud,
            MaxActiveEmbedding = MaxActiveEmbedding,
            MaxQueuedPerClient = MaxQueuedPerClient,
            MaxQueuedTotal = MaxQueuedTotal,
            DefaultTimeoutSeconds = DefaultTimeoutSeconds,
        };

        public static PolicyDto From(InferenceQueuePolicy p) => new()
        {
            Enabled = p.Enabled,
            MaxActiveLocalGeneration = p.MaxActiveLocalGeneration,
            MaxActiveFreshContexts = p.MaxActiveFreshContexts,
            MaxActiveCloud = p.MaxActiveCloud,
            MaxActiveEmbedding = p.MaxActiveEmbedding,
            MaxQueuedPerClient = p.MaxQueuedPerClient,
            MaxQueuedTotal = p.MaxQueuedTotal,
            DefaultTimeoutSeconds = p.DefaultTimeoutSeconds,
        };
    }
}

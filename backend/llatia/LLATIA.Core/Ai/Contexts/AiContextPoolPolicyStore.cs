
using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Ai.Contexts;

public sealed class AiContextPoolPolicyStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private AiContextPoolPolicy _policy = AiContextPoolPolicy.Default.Normalized();

    public AiContextPoolPolicyStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();
    }

    public AiContextPoolPolicy Get() { lock (_gate) return _policy; }

    public void Set(AiContextPoolPolicy policy)
    {
        lock (_gate) { _policy = (policy ?? AiContextPoolPolicy.Default).Normalized(); Save(); }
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
        public int MaxIdlePerKey { get; set; } = 2;
        public int MaxActivePerKey { get; set; } = 4;
        public int MaxTotalActive { get; set; } = 4;
        public int MaxTotalIdle { get; set; } = 2;
        public int IdleDisposeSeconds { get; set; } = 120;
        public int MaxContextAgeSeconds { get; set; } = 1800;
        public int BorrowWaitTimeoutSeconds { get; set; } = 20;

        public AiContextPoolPolicy ToPolicy() => new()
        {
            Enabled = Enabled,
            MaxIdlePerKey = MaxIdlePerKey,
            MaxActivePerKey = MaxActivePerKey,
            MaxTotalActive = MaxTotalActive,
            MaxTotalIdle = MaxTotalIdle,
            IdleDisposeSeconds = IdleDisposeSeconds,
            MaxContextAgeSeconds = MaxContextAgeSeconds,
            BorrowWaitTimeoutSeconds = BorrowWaitTimeoutSeconds,
        };

        public static PolicyDto From(AiContextPoolPolicy p) => new()
        {
            Enabled = p.Enabled,
            MaxIdlePerKey = p.MaxIdlePerKey,
            MaxActivePerKey = p.MaxActivePerKey,
            MaxTotalActive = p.MaxTotalActive,
            MaxTotalIdle = p.MaxTotalIdle,
            IdleDisposeSeconds = p.IdleDisposeSeconds,
            MaxContextAgeSeconds = p.MaxContextAgeSeconds,
            BorrowWaitTimeoutSeconds = p.BorrowWaitTimeoutSeconds,
        };
    }
}

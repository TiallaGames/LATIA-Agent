
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Subagents;

public sealed class SubagentPolicyStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private SubagentSupervisorPolicy _policy = SubagentSupervisorPolicy.Default.Normalized();

    public SubagentPolicyStore(string path)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        Load();
    }

    public SubagentSupervisorPolicy Get() { lock (_gate) return _policy; }

    public void Set(SubagentSupervisorPolicy policy)
    {
        lock (_gate) { _policy = (policy ?? SubagentSupervisorPolicy.Default).Normalized(); Save(); }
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
        public int GlobalMaxConcurrent { get; set; } = 2;
        public int PerParentMax { get; set; } = 2;
        public int MaxFanOut { get; set; } = 3;
        public int PerSubagentDefault { get; set; } = 1;
        public int MaxDepth { get; set; } = 1;
        public bool AllowRecursiveDelegation { get; set; }
        public bool AllowPluginContributedSubagents { get; set; }
        public bool AllowLlmAssistedSelection { get; set; }
        public bool RequireApprovalForSideEffects { get; set; } = true;
        public bool AllowPartialResults { get; set; } = true;
        public int DefaultTimeoutSeconds { get; set; } = 90;

        public SubagentSupervisorPolicy ToPolicy() => new()
        {
            Enabled = Enabled,
            Concurrency = new SubagentConcurrencyPolicy
            {
                GlobalMaxConcurrent = GlobalMaxConcurrent,
                PerParentMax = PerParentMax,
                MaxFanOut = MaxFanOut,
                PerSubagentDefault = PerSubagentDefault,
            },
            MaxDepth = MaxDepth,
            AllowRecursiveDelegation = AllowRecursiveDelegation,
            AllowPluginContributedSubagents = AllowPluginContributedSubagents,
            AllowLlmAssistedSelection = AllowLlmAssistedSelection,
            RequireApprovalForSideEffects = RequireApprovalForSideEffects,
            AllowPartialResults = AllowPartialResults,
            DefaultTimeoutSeconds = DefaultTimeoutSeconds,
        };

        public static PolicyDto From(SubagentSupervisorPolicy p)
        {
            var c = p.Concurrency ?? SubagentConcurrencyPolicy.Default;
            return new PolicyDto
            {
                Enabled = p.Enabled,
                GlobalMaxConcurrent = c.GlobalMaxConcurrent,
                PerParentMax = c.PerParentMax,
                MaxFanOut = c.MaxFanOut,
                PerSubagentDefault = c.PerSubagentDefault,
                MaxDepth = p.MaxDepth,
                AllowRecursiveDelegation = p.AllowRecursiveDelegation,
                AllowPluginContributedSubagents = p.AllowPluginContributedSubagents,
                AllowLlmAssistedSelection = p.AllowLlmAssistedSelection,
                RequireApprovalForSideEffects = p.RequireApprovalForSideEffects,
                AllowPartialResults = p.AllowPartialResults,
                DefaultTimeoutSeconds = p.DefaultTimeoutSeconds,
            };
        }
    }
}

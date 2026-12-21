
using System;
using LLATIA.Core.Ai;

namespace LLATIA.Core;

public enum HostState
{
    Initializing = 0,
    Online = 1,
    Offline = 2,
    ShuttingDown = 3,
    Stopped = 4,
    Faulted = 5
}

public enum BackgroundEngineMode
{
    Auto = 0,
    Cloud = 1,
    Local = 2,
    None = 3
}

public sealed class LocalEngineConfig
{
    public string ModelPath { get; set; } = string.Empty;
    public uint ContextSize { get; set; } = LocalModelDefaults.ContextLength;
    public int GpuLayerCount { get; set; } = 0;
    public int? Threads { get; set; }
}

public sealed class CloudEngineConfig
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "gpt-4o-mini";
    public string? Organization { get; set; }
}

public sealed class TiallaHostOptions
{
    public const string SectionName = "Tialla";

    public string DatabasePath { get; set; } = "tialla-memory.db";

    public LocalEngineConfig? Local { get; set; }
    public CloudEngineConfig? Cloud { get; set; }

    public bool PreferLocal { get; set; } = true;

    public BackgroundEngineMode BackgroundEngine { get; set; } = BackgroundEngineMode.Auto;

    public string? ActivePersonaId { get; set; }

    public string PersonaDirectory { get; set; } = "personas";

    public int ShutdownTimeoutSeconds { get; set; } = 10;

    public bool HasLocal => Local is not null && !string.IsNullOrWhiteSpace(Local.ModelPath);

    public bool HasCloud =>
        Cloud is not null &&
        !string.IsNullOrWhiteSpace(Cloud.ApiKey) &&
        !string.IsNullOrWhiteSpace(Cloud.BaseUrl) &&
        !string.IsNullOrWhiteSpace(Cloud.Model);

    public LlamaEngineOptions BuildBaseLocalOptions()
    {
        if (!HasLocal) throw new InvalidOperationException("Local engine is not configured.");
        return new LlamaEngineOptions
        {
            ModelPath = Local!.ModelPath,
            ContextSize = Local.ContextSize,
            GpuLayerCount = Local.GpuLayerCount,
            Threads = Local.Threads
        };
    }

    public CloudEngineOptions BuildCloudOptions()
    {
        if (!HasCloud) throw new InvalidOperationException("Cloud engine is not configured.");
        return new CloudEngineOptions
        {
            BaseUrl = Cloud!.BaseUrl,
            ApiKey = Cloud.ApiKey,
            Model = Cloud.Model,
            Organization = Cloud.Organization
        };
    }
}

using System;
using LLATIA.Core.Ai;

namespace LLATIA.Server;

public sealed record OpenAiServerOptions
{
    public bool Enabled { get; init; } = false;

    public bool CompanionOnly { get; init; }

    public string Host { get; init; } = "127.0.0.1";

    public int Port { get; init; } = 1234;

    public int DefaultMaxTokens { get; init; } = LocalModelDefaults.OutputBudgetTokens;

    public string? ApiKey { get; init; }

    public Func<string?>? ApiKeyProvider { get; init; }

    public string Url => $"http://{Host}:{Port}";
}

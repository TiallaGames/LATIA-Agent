namespace LLATIA.Agent.Engine;

internal static class ReasoningStreamTimeoutPolicy
{
    private static readonly (string Slug, TimeSpan Floor)[] Floors =
    [
        ("grok-4-fast-non-reasoning", TimeSpan.FromSeconds(180)),
        ("grok-4-fast-reasoning", TimeSpan.FromSeconds(300)),
        ("nemotron-3.5-lightning", TimeSpan.FromSeconds(300)),
        ("nemotron-3-ultra", TimeSpan.FromSeconds(600)),
        ("nemotron-3-super", TimeSpan.FromSeconds(600)),
        ("nemotron-3-nano", TimeSpan.FromSeconds(300)),
        ("deepseek-r1", TimeSpan.FromSeconds(600)),
        ("deepseek-reasoner", TimeSpan.FromSeconds(600)),
        ("deepseek-v4-flash", TimeSpan.FromSeconds(600)),
        ("deepseek-v4-pro", TimeSpan.FromSeconds(600)),
        ("claude-sonnet-4.6", TimeSpan.FromSeconds(180)),
        ("claude-sonnet-4.5", TimeSpan.FromSeconds(180)),
        ("claude-sonnet-5", TimeSpan.FromSeconds(180)),
        ("claude-opus-4", TimeSpan.FromSeconds(240)),
        ("claude-opus-5", TimeSpan.FromSeconds(240)),
        ("claude-fable", TimeSpan.FromSeconds(600)),
        ("grok-4.20-reasoning", TimeSpan.FromSeconds(300)),
        ("x-preview-f-free", TimeSpan.FromSeconds(300)),
        ("inkling", TimeSpan.FromSeconds(300)),
        ("ox-alpha", TimeSpan.FromSeconds(300)),
        ("qwq-32b", TimeSpan.FromSeconds(300)),
        ("qwen3", TimeSpan.FromSeconds(180)),
        ("o1-preview", TimeSpan.FromSeconds(600)),
        ("o3-mini", TimeSpan.FromSeconds(300)),
        ("o4-mini", TimeSpan.FromSeconds(300)),
        ("o1-mini", TimeSpan.FromSeconds(600)),
        ("o1-pro", TimeSpan.FromSeconds(600)),
        ("o3-pro", TimeSpan.FromSeconds(600)),
        ("grok-4.6", TimeSpan.FromSeconds(300)),
        ("grok-4.5", TimeSpan.FromSeconds(300)),
        ("o1", TimeSpan.FromSeconds(600)),
        ("o3", TimeSpan.FromSeconds(600)),
    ];

    internal static TimeSpan ApplyDefaultFloor(string? model, TimeSpan configured)
    {
        if (configured != AgentEngineOptions.DefaultStaleTimeout)
        {
            return configured;
        }

        var floor = ResolveFloor(model);
        return floor is { } value && value > configured ? value : configured;
    }

    internal static TimeSpan? ResolveFloor(string? model)
    {
        var value = model?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var separator = value.LastIndexOf('/');
        var slug = separator >= 0 ? value[(separator + 1)..] : value;
        foreach (var (candidate, floor) in Floors)
        {
            if (!slug.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (slug.Length == candidate.Length || slug[candidate.Length] is '-' or '.' or '_' or ':')
            {
                return floor;
            }
        }

        return null;
    }
}

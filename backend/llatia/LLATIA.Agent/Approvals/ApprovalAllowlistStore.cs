
using System.Collections;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Approvals;

public interface IApprovalAllowlistStore
{
    Task<IReadOnlySet<string>> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(
        IReadOnlySet<string> entries,
        CancellationToken cancellationToken = default);
}

public sealed class AgentConfigApprovalAllowlistStore : IApprovalAllowlistStore
{
    private readonly AgentHome _home;
    private readonly AgentConfigStore _configStore;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AgentConfigApprovalAllowlistStore(AgentHome home)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _configStore = new AgentConfigStore(home);
    }

    public async Task<IReadOnlySet<string>> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = await AgentConfigSnapshot.LoadAsync(
                _home,
                cancellationToken: cancellationToken);
            return ReadEntries(snapshot.Resolve("command_allowlist"));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        IReadOnlySet<string> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _home.EnsureDirectoryStructure();
            var normalized = entries
                .Where(entry => !string.IsNullOrWhiteSpace(entry))
                .Select(entry => entry.Trim())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            await _configStore.SetAsync(
                "command_allowlist",
                normalized,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static IReadOnlySet<string> ReadEntries(object? value)
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        if (value is string single)
        {
            if (!string.IsNullOrWhiteSpace(single))
            {
                entries.Add(single.Trim());
            }

            return entries;
        }

        if (value is not IEnumerable enumerable)
        {
            return entries;
        }

        foreach (var item in enumerable)
        {
            if (item is string text && !string.IsNullOrWhiteSpace(text))
            {
                entries.Add(text.Trim());
            }
        }

        return entries;
    }
}

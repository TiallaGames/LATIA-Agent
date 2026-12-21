using LLATIA.Agent.Config;

namespace LLATIA.Agent.Secrets;

public sealed class EnvironmentSecretSource : ISecretSource
{
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly Dictionary<string, SecretLocator> _locators = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public EnvironmentSecretSource(AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _environment = configuration.Environment;
    }

    public string Id => "environment-legacy";

    public string DisplayName => "Environment (legacy, read-only)";

    public ValueTask<SecretHandle?> ResolveAsync(
        SecretRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsUsableInlineValue(request.LegacyInlineValue))
        {
            var id = Guid.NewGuid().ToString("N");
            lock (_gate)
            {
                _locators[id] = new SecretLocator(null, request.LegacyInlineValue!.Trim());
            }
            return ValueTask.FromResult<SecretHandle?>(new SecretHandle(
                id,
                Id,
                request.Scope,
                "legacy inline configuration",
                DateTimeOffset.UtcNow));
        }

        foreach (var name in request.CandidateNames)
        {
            if (!_environment.TryGetValue(name, out var value)
                || !Providers.ProviderCredential.IsUsableForProvider(request.Scope, value))
            {
                continue;
            }
            var id = Guid.NewGuid().ToString("N");
            lock (_gate)
            {
                _locators[id] = new SecretLocator(name, null);
            }
            return ValueTask.FromResult<SecretHandle?>(new SecretHandle(
                id,
                Id,
                request.Scope,
                name,
                DateTimeOffset.UtcNow));
        }
        return ValueTask.FromResult<SecretHandle?>(null);
    }

    public ValueTask<ISecretLease> LeaseAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        cancellationToken.ThrowIfCancellationRequested();
        SecretLocator locator;
        lock (_gate)
        {
            if (!_locators.TryGetValue(handle.Id, out locator!))
            {
                throw new InvalidOperationException("The environment secret handle is unknown.");
            }
        }
        var value = locator.InlineValue;
        if (value is null
            && (locator.EnvironmentName is null
                || !_environment.TryGetValue(locator.EnvironmentName, out value)
                || string.IsNullOrWhiteSpace(value)))
        {
            throw new InvalidOperationException("The environment secret is no longer available.");
        }
        return ValueTask.FromResult<ISecretLease>(new MemorySecretLease(handle, value));
    }

    public ValueTask<SecretSourceHealth> CheckHealthAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new SecretSourceHealth(
            Id,
            DisplayName,
            SecretSourceHealthStatus.Healthy,
            "Read-only compatibility source; values are hidden and should be migrated.",
            DateTimeOffset.UtcNow));
    }

    private static bool IsUsableInlineValue(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && !value.StartsWith("op://", StringComparison.OrdinalIgnoreCase)
           && !value.StartsWith("bw://", StringComparison.OrdinalIgnoreCase);

    private sealed record SecretLocator(string? EnvironmentName, string? InlineValue);
}

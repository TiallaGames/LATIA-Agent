using LLATIA.Agent.SafetyTwin;

namespace LLATIA.Agent.Secrets;

public sealed record SecretHandle(
    string Id,
    string SourceId,
    string Scope,
    string DisplayName,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ExpiresUtc = null)
{
    public override string ToString()
        => $"SecretHandle(Source={SourceId}, Scope={Scope}, Value=[unavailable])";
}

public sealed record SecretRequest
{
    public required string Scope { get; init; }

    public IReadOnlyList<string> CandidateNames { get; init; } = [];

    public string? ExternalReference { get; init; }

    public string? LegacyInlineValue { get; init; }

    public bool AllowPersistentStore { get; init; } = true;

    public override string ToString()
        => $"SecretRequest(Scope={Scope}, Candidates={CandidateNames.Count}, Value=[redacted])";
}

public enum SecretSourceHealthStatus
{
    Healthy = 0,
    Unavailable = 1,
    Locked = 2,
    Misconfigured = 3,
    Unsupported = 4,
}

public sealed record SecretSourceHealth(
    string SourceId,
    string DisplayName,
    SecretSourceHealthStatus Status,
    string Detail,
    DateTimeOffset CheckedUtc);

public interface ISecretLease : IAsyncDisposable
{
    SecretHandle Handle { get; }

    ValueTask<T> UseAsync<T>(
        Func<ReadOnlyMemory<char>, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default);
}

public interface ISecretSource
{
    string Id { get; }

    string DisplayName { get; }

    ValueTask<SecretHandle?> ResolveAsync(
        SecretRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<ISecretLease> LeaseAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default);

    ValueTask<SecretSourceHealth> CheckHealthAsync(
        CancellationToken cancellationToken = default);
}

public interface IRefreshableSecretSource
{
    ValueTask<bool> RefreshAsync(
        SecretHandle handle,
        string? rejectedCredentialFingerprint,
        CancellationToken cancellationToken = default);
}

public sealed record SecretStoreRequest
{
    public required string Scope { get; init; }

    public required string DisplayName { get; init; }
}

public interface IWritableSecretSource
{
    ValueTask<SecretHandle> StoreAsync(
        SecretStoreRequest request,
        ReadOnlyMemory<char> value,
        CancellationToken cancellationToken = default);

    ValueTask<bool> DeleteAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default);
}

internal sealed class MemorySecretLease : ISecretLease
{
    private char[]? _material;

    public MemorySecretLease(SecretHandle handle, string material)
    {
        Handle = handle ?? throw new ArgumentNullException(nameof(handle));
        ArgumentException.ThrowIfNullOrWhiteSpace(material);
        LLATIA.Trust.SecretRedactor.RememberKnownSecret(material);
        _material = material.ToCharArray();
    }

    public SecretHandle Handle { get; }

    public async ValueTask<T> UseAsync<T>(
        Func<ReadOnlyMemory<char>, CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        var material = _material
            ?? throw new ObjectDisposedException(nameof(MemorySecretLease));
        SafetyTwinRuntime.AuthorizeCredential(Handle.Scope);
        SafetyTwinRuntime.CommitCredential(Handle.Scope);
        return await operation(material, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        var material = Interlocked.Exchange(ref _material, null);
        if (material is not null)
        {
            Array.Clear(material);
        }
        return ValueTask.CompletedTask;
    }
}

public sealed class CompositeSecretSource : ISecretSource, IRefreshableSecretSource
{
    private readonly IReadOnlyList<ISecretSource> _sources;
    private readonly IReadOnlyDictionary<string, ISecretSource> _byId;

    public CompositeSecretSource(IEnumerable<ISecretSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToArray();
        _byId = _sources.ToDictionary(source => source.Id, StringComparer.OrdinalIgnoreCase);
    }

    public string Id => "desktop-composite";

    public string DisplayName => "Desktop secret sources";

    public async ValueTask<SecretHandle?> ResolveAsync(
        SecretRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var source in _sources)
        {
            var handle = await source.ResolveAsync(request, cancellationToken).ConfigureAwait(false);
            if (handle is not null)
            {
                return handle;
            }
        }
        return null;
    }

    public ValueTask<ISecretLease> LeaseAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!_byId.TryGetValue(handle.SourceId, out var source))
        {
            throw new InvalidOperationException("The secret handle source is no longer available.");
        }
        return source.LeaseAsync(handle, cancellationToken);
    }

    public ValueTask<bool> RefreshAsync(
        SecretHandle handle,
        string? rejectedCredentialFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return _byId.TryGetValue(handle.SourceId, out var source)
               && source is IRefreshableSecretSource refreshable
            ? refreshable.RefreshAsync(
                handle,
                rejectedCredentialFingerprint,
                cancellationToken)
            : ValueTask.FromResult(false);
    }

    public async ValueTask<SecretSourceHealth> CheckHealthAsync(
        CancellationToken cancellationToken = default)
    {
        var health = new List<SecretSourceHealth>(_sources.Count);
        foreach (var source in _sources)
        {
            health.Add(await source.CheckHealthAsync(cancellationToken).ConfigureAwait(false));
        }
        var healthy = health.Count(item => item.Status == SecretSourceHealthStatus.Healthy);
        return new SecretSourceHealth(
            Id,
            DisplayName,
            healthy > 0 ? SecretSourceHealthStatus.Healthy : SecretSourceHealthStatus.Unavailable,
            $"{healthy}/{health.Count} source(s) available; values are never included in health output.",
            DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<SecretSourceHealth>> CheckAllHealthAsync(
        CancellationToken cancellationToken = default)
    {
        var results = new List<SecretSourceHealth>(_sources.Count);
        foreach (var source in _sources)
        {
            results.Add(await source.CheckHealthAsync(cancellationToken).ConfigureAwait(false));
        }
        return results;
    }

    public async ValueTask<SecretHandle> StoreAsync(
        SecretStoreRequest request,
        ReadOnlyMemory<char> value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var source in _sources.OfType<IWritableSecretSource>())
        {
            return await source.StoreAsync(request, value, cancellationToken).ConfigureAwait(false);
        }
        throw new NotSupportedException("No writable Desktop secret source is available.");
    }

    public async ValueTask<bool> DeleteAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!_byId.TryGetValue(handle.SourceId, out var source)
            || source is not IWritableSecretSource writable)
        {
            return false;
        }
        return await writable.DeleteAsync(handle, cancellationToken).ConfigureAwait(false);
    }
}

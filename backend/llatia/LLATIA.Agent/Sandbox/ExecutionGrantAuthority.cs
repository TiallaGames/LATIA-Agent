using System.Collections.Concurrent;

namespace LLATIA.Agent.Sandbox;

public sealed class ExecutionGrantAuthority
{
    public static readonly TimeSpan DefaultGrantLifetime = TimeSpan.FromMinutes(1);

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly ConcurrentDictionary<string, GrantRegistration> _registrations =
        new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _grantLifetime;

    public ExecutionGrantAuthority(
        TimeProvider? timeProvider = null,
        TimeSpan? grantLifetime = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _grantLifetime = grantLifetime ?? DefaultGrantLifetime;
        if (_grantLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(grantLifetime));
        }
    }

    public int OutstandingGrantCount => _registrations.Count;

    public int CleanupExpired()
    {
        var now = _timeProvider.GetUtcNow();
        var removed = 0;
        foreach (var pair in _registrations)
        {
            if (pair.Value.ExpiresAt > now
                || !_registrations.TryRemove(
                    new KeyValuePair<string, GrantRegistration>(pair.Key, pair.Value)))
            {
                continue;
            }

            removed++;
        }

        return removed;
    }

    internal ExecutionCapabilityGrant IssueApproved(
        ExecutionCapabilityRequest request,
        string approvalRequestId,
        bool unrestricted = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalRequestId);

        var normalized = request.NormalizeAndValidate();
        CleanupExpired();
        var issuedAt = _timeProvider.GetUtcNow();
        var expiresAt = issuedAt + _grantLifetime;

        while (true)
        {
            var grantId = $"grant_{Guid.NewGuid():N}";
            var registration = new GrantRegistration(
                normalized,
                approvalRequestId.Trim(),
                issuedAt,
                expiresAt,
                unrestricted);
            if (!_registrations.TryAdd(grantId, registration))
            {
                continue;
            }

            return new ExecutionCapabilityGrant(grantId, expiresAt, this, unrestricted);
        }
    }

    internal bool TryConsume(
        ExecutionCapabilityGrant grant,
        ExecutionCapabilityRequest actualRequest,
        out ConsumedExecutionCapabilityGrant? consumed)
    {
        consumed = null;
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(actualRequest);

        if (!ReferenceEquals(grant.Authority, this)
            || !_registrations.TryRemove(grant.Id, out var registration))
        {
            return false;
        }

        ExecutionCapabilityRequest normalized;
        try
        {
            normalized = actualRequest.NormalizeAndValidate();
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or NotSupportedException
                or UnauthorizedAccessException)
        {
            return false;
        }

        if (_timeProvider.GetUtcNow() >= registration.ExpiresAt
            || !Matches(registration.Request, normalized))
        {
            return false;
        }

        consumed = new ConsumedExecutionCapabilityGrant(
            grant.Id,
            registration.ApprovalRequestId,
            registration.Request,
            registration.IssuedAt,
            registration.ExpiresAt,
            registration.Unrestricted);
        return true;
    }

    internal bool Revoke(ExecutionCapabilityGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        return ReferenceEquals(grant.Authority, this)
               && _registrations.TryRemove(grant.Id, out _);
    }

    private static bool Matches(
        ExecutionCapabilityRequest approved,
        ExecutionCapabilityRequest actual) =>
        string.Equals(approved.SessionId, actual.SessionId, StringComparison.Ordinal)
        && string.Equals(approved.ToolCallId, actual.ToolCallId, StringComparison.Ordinal)
        && string.Equals(approved.ToolName, actual.ToolName, StringComparison.Ordinal)
        && string.Equals(approved.WorkspaceRoot, actual.WorkspaceRoot, PathComparison)
        && string.Equals(approved.WorkingDirectory, actual.WorkingDirectory, PathComparison)
        && approved.Capabilities == actual.Capabilities
        && string.Equals(approved.BaseProfileId, actual.BaseProfileId, StringComparison.Ordinal)
        && approved.MaximumLeaseLifetime == actual.MaximumLeaseLifetime;

    private sealed record GrantRegistration(
        ExecutionCapabilityRequest Request,
        string ApprovalRequestId,
        DateTimeOffset IssuedAt,
        DateTimeOffset ExpiresAt,
        bool Unrestricted);
}

public sealed class ExecutionCapabilityGrant
{
    internal ExecutionCapabilityGrant(
        string id,
        DateTimeOffset expiresAt,
        ExecutionGrantAuthority authority,
        bool unrestricted = false)
    {
        Id = id;
        ExpiresAt = expiresAt;
        Authority = authority;
        IsUnrestricted = unrestricted;
    }

    public string Id { get; }

    public DateTimeOffset ExpiresAt { get; }

    internal ExecutionGrantAuthority Authority { get; }
    internal bool IsUnrestricted { get; }

    internal bool TryConsume(
        ExecutionCapabilityRequest actualRequest,
        out ConsumedExecutionCapabilityGrant? consumed) =>
        Authority.TryConsume(this, actualRequest, out consumed);

    internal bool Revoke() => Authority.Revoke(this);
}

internal sealed record ConsumedExecutionCapabilityGrant(
    string GrantId,
    string ApprovalRequestId,
    ExecutionCapabilityRequest Request,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    bool Unrestricted);

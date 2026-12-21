using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace LLATIA.Services.Agent;

public sealed partial class WorkspaceContributionRegistry : IWorkspaceContributionRegistry
{
    private readonly object _sync = new();
    private Dictionary<ContributionKey, RegisteredContribution> _entries = new();
    private readonly Dictionary<(Type Type, string Area), object> _snapshots = new();
    private long _sequence;
    private long _registrationId;
    private long _version;

    public event EventHandler<WorkspaceContributionsChangedEventArgs>? Changed;

    public long Version
    {
        get
        {
            lock (_sync)
            {
                return _version;
            }
        }
    }

    public IDisposable Register(WorkspaceContribution contribution)
        => RegisterMany([contribution]);

    public IDisposable RegisterMany(IEnumerable<WorkspaceContribution> contributions)
    {
        ArgumentNullException.ThrowIfNull(contributions);
        var supplied = contributions.ToArray();
        if (supplied.Length == 0)
        {
            return EmptyRegistration.Instance;
        }

        WorkspaceContributionsChangedEventArgs changed;
        RegistrationToken[] tokens;
        lock (_sync)
        {
            var next = new Dictionary<ContributionKey, RegisteredContribution>(_entries);
            tokens = new RegistrationToken[supplied.Length];
            for (var index = 0; index < supplied.Length; index++)
            {
                var contribution = supplied[index]
                    ?? throw new ArgumentException("Contribution batches cannot contain null.", nameof(contributions));
                Validate(contribution);
                var key = new ContributionKey(contribution.Kind, contribution.Area, contribution.Id);
                if (next.TryGetValue(key, out var existing)
                    && !string.Equals(
                        existing.Contribution.Source.Id,
                        contribution.Source.Id,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Contribution '{contribution.Id}' in '{contribution.Area}' is already owned by "
                        + $"'{existing.Contribution.Source.Id}' and cannot be replaced by "
                        + $"'{contribution.Source.Id}'.");
                }

                var registrationId = ++_registrationId;
                next[key] = new RegisteredContribution(
                    contribution,
                    ++_sequence,
                    registrationId);
                tokens[index] = new RegistrationToken(key, registrationId);
            }

            _entries = next;
            var areas = supplied.Select(item => item.Area).Distinct(StringComparer.Ordinal).ToArray();
            InvalidateSnapshots(areas);
            changed = new WorkspaceContributionsChangedEventArgs(++_version, areas);
        }

        Changed?.Invoke(this, changed);
        return new Registration(this, tokens);
    }

    public IReadOnlyList<TContribution> GetArea<TContribution>(string area)
        where TContribution : WorkspaceContribution
    {
        ValidateArea(area);
        lock (_sync)
        {
            var cacheKey = (typeof(TContribution), area);
            if (_snapshots.TryGetValue(cacheKey, out var cached))
            {
                return (IReadOnlyList<TContribution>)cached;
            }

            IReadOnlyList<TContribution> resolved = _entries.Values
                .Where(entry => entry.Contribution.IsEnabled
                                && string.Equals(entry.Contribution.Area, area, StringComparison.Ordinal)
                                && entry.Contribution is TContribution)
                .OrderBy(entry => entry.Contribution.Order)
                .ThenBy(entry => entry.Sequence)
                .Select(entry => (TContribution)entry.Contribution)
                .ToArray();
            _snapshots[cacheKey] = resolved;
            return resolved;
        }
    }

    public bool TryGet<TContribution>(
        string area,
        string id,
        out TContribution? contribution)
        where TContribution : WorkspaceContribution
    {
        contribution = GetArea<TContribution>(area).FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.Ordinal));
        return contribution is not null;
    }

    private void Remove(IReadOnlyList<RegistrationToken> tokens)
    {
        WorkspaceContributionsChangedEventArgs? changed = null;
        lock (_sync)
        {
            var touched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in tokens)
            {
                if (_entries.TryGetValue(token.Key, out var current)
                    && current.RegistrationId == token.RegistrationId)
                {
                    _entries.Remove(token.Key);
                    touched.Add(token.Key.Area);
                }
            }

            if (touched.Count > 0)
            {
                var areas = touched.ToArray();
                InvalidateSnapshots(areas);
                changed = new WorkspaceContributionsChangedEventArgs(++_version, areas);
            }
        }

        if (changed is not null)
        {
            Changed?.Invoke(this, changed);
        }
    }

    private void InvalidateSnapshots(IReadOnlyCollection<string> areas)
    {
        foreach (var key in _snapshots.Keys.Where(key => areas.Contains(key.Area)).ToArray())
        {
            _snapshots.Remove(key);
        }
    }

    private static void Validate(WorkspaceContribution contribution)
    {
        ValidateToken(contribution.Id, nameof(contribution.Id));
        ValidateArea(contribution.Area);
        if (string.IsNullOrWhiteSpace(contribution.FallbackTitle))
        {
            throw new ArgumentException("A contribution fallback title is required.", nameof(contribution));
        }

        if (contribution.Source.Trust == WorkspaceContributionTrust.Core
            && !string.Equals(contribution.Source.Id, "core", StringComparison.Ordinal))
        {
            throw new ArgumentException("Core contribution provenance is malformed.", nameof(contribution));
        }

        if (contribution.Source.Trust == WorkspaceContributionTrust.TrustedAssembly
            && string.IsNullOrWhiteSpace(contribution.Source.AssemblyName))
        {
            throw new ArgumentException("Trusted contribution provenance is missing its assembly.", nameof(contribution));
        }
        if (contribution.Source.Trust == WorkspaceContributionTrust.IsolatedPlugin
            && (string.IsNullOrWhiteSpace(contribution.Source.PublisherId)
                || !contribution.Source.Id.StartsWith("plugin:", StringComparison.Ordinal)))
        {
            throw new ArgumentException("Isolated plugin provenance is malformed.", nameof(contribution));
        }

        switch (contribution)
        {
            case WorkspaceCommandContribution command:
                ValidateToken(command.CommandId, nameof(command.CommandId));
                break;
            case WorkspaceKeybindingContribution keybinding:
                ValidateToken(keybinding.CommandId, nameof(keybinding.CommandId));
                if (string.IsNullOrWhiteSpace(keybinding.Gesture))
                {
                    throw new ArgumentException("A keybinding gesture is required.", nameof(contribution));
                }
                break;
            case WorkspacePaneContribution pane:
                ValidateToken(pane.PaneId, nameof(pane.PaneId));
                if (!double.IsFinite(pane.MinimumSize) || pane.MinimumSize < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(contribution), "Pane minimum size must be finite and nonnegative.");
                }
                break;
            case WorkspaceSidebarContribution sidebar:
                ValidateToken(sidebar.SidebarId, nameof(sidebar.SidebarId));
                break;
            case WorkspaceStatusContribution status:
                ValidateToken(status.StatusId, nameof(status.StatusId));
                break;
            case WorkspaceSettingsContribution settings when string.IsNullOrWhiteSpace(settings.Route):
                throw new ArgumentException("A Settings contribution route is required.", nameof(contribution));
            case WorkspaceSessionActionContribution action:
                ValidateToken(action.ActionId, nameof(action.ActionId));
                break;
        }
    }

    private static void ValidateArea(string area)
    {
        ValidateToken(area, nameof(area));
        if (!area.Contains('.', StringComparison.Ordinal))
        {
            throw new ArgumentException("Contribution areas must be namespaced.", nameof(area));
        }
    }

    private static void ValidateToken(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || !ContributionTokenPattern().IsMatch(value))
        {
            throw new ArgumentException(
                "Contribution ids must contain only letters, digits, '.', '_', ':', or '-'.",
                parameterName);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ContributionTokenPattern();

    private readonly record struct ContributionKey(
        WorkspaceContributionKind Kind,
        string Area,
        string Id);

    private sealed record RegisteredContribution(
        WorkspaceContribution Contribution,
        long Sequence,
        long RegistrationId);

    private readonly record struct RegistrationToken(
        ContributionKey Key,
        long RegistrationId);

    private sealed class Registration(
        WorkspaceContributionRegistry owner,
        IReadOnlyList<RegistrationToken> tokens) : IDisposable
    {
        private WorkspaceContributionRegistry? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Remove(tokens);
        }
    }

    private sealed class EmptyRegistration : IDisposable
    {
        public static EmptyRegistration Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}

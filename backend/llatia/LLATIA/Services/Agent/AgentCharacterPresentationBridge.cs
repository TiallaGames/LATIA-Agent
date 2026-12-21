using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Events;
using LLATIA.Core.Persona;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Services.Agent;

public sealed class AgentCharacterPresentationBridge : IHostedService, IAsyncDisposable
{
    private readonly IAgentEventBus _events;
    private readonly ICharacterPresentationService _presentation;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private readonly Dictionary<LeaseKey, OwnedLease> _owned = new();
    private readonly Dictionary<string, string> _activeTurns = new(StringComparer.Ordinal);
    private IAgentEventSubscription? _subscription;
    private Task? _pump;
    private bool _stopped;

    public AgentCharacterPresentationBridge(
        IAgentEventBus events,
        ICharacterPresentationService presentation)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _presentation = presentation ?? throw new ArgumentNullException(nameof(presentation));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_subscription is not null || _stopped)
            {
                return Task.CompletedTask;
            }

            _subscription = _events.Subscribe();
            _pump = PumpAsync(_subscription, _lifetime.Token);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        IAgentEventSubscription? subscription;
        Task? pump;
        lock (_sync)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _lifetime.Cancel();
            subscription = _subscription;
            pump = _pump;
            _subscription = null;
            _pump = null;
        }

        if (subscription is not null)
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
        }

        if (pump is not null)
        {
            try
            {
                await pump.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
            {
            }
        }

        ClearOwnedLeases();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task PumpAsync(
        IAgentEventSubscription subscription,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var agentEvent in subscription.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                Apply(agentEvent);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void Apply(AgentEvent agentEvent)
    {
        lock (_sync)
        {
            var sessionId = agentEvent.SessionId?.Trim();
            _activeTurns.TryGetValue(sessionId ?? string.Empty, out var activeTurn);
            var transition = AgentCharacterPresentationMapper.Map(agentEvent, activeTurn);
            if (transition is null)
            {
                return;
            }

            if (transition.Operation == AgentCharacterPresentationOperation.End)
            {
                EndOwnedLocked(new LeaseKey(transition.SessionId, transition.CorrelationId));
                return;
            }

            var cue = transition.Cue
                      ?? throw new InvalidOperationException("A presentation transition must specify a cue.");
            var key = new LeaseKey(transition.SessionId, transition.CorrelationId);
            if (_owned.TryGetValue(key, out var unchanged)
                && unchanged.Cue == cue
                && transition.Duration is null
                && !transition.ResetSession)
            {
                if (transition.EndWaiting)
                {
                    EndMatchingLocked(candidate =>
                        candidate != key
                        && string.Equals(candidate.SessionId, transition.SessionId, StringComparison.Ordinal)
                        && _owned.TryGetValue(candidate, out var owned)
                        && owned.Cue == CharacterPresentationCue.Waiting);
                }

                return;
            }

            var lease = _presentation.Present(new CharacterPresentationRequest
            {
                SessionId = transition.SessionId,
                Layer = CharacterPresentationLayer.Activity,
                Cue = cue,
                CorrelationId = transition.CorrelationId,
                Priority = transition.Priority,
                Duration = transition.Duration,
                Source = "agent-lifecycle",
            });

            if (_owned.TryGetValue(key, out var previous))
            {
                _owned[key] = new OwnedLease(cue, lease);
                previous.Lease.Dispose();
            }
            else
            {
                _owned.Add(key, new OwnedLease(cue, lease));
            }

            if (transition.ResetSession)
            {
                EndMatchingLocked(candidate =>
                    string.Equals(candidate.SessionId, transition.SessionId, StringComparison.Ordinal)
                    && candidate != key);
            }
            else if (transition.EndWaiting)
            {
                EndMatchingLocked(candidate =>
                    candidate != key
                    && string.Equals(candidate.SessionId, transition.SessionId, StringComparison.Ordinal)
                    && _owned.TryGetValue(candidate, out var owned)
                    && owned.Cue == CharacterPresentationCue.Waiting);
            }

            if (transition.OpensTurn)
            {
                _activeTurns[transition.SessionId] = transition.CorrelationId;
            }
            else if (transition.ClosesTurn)
            {
                _activeTurns.Remove(transition.SessionId);
            }
        }
    }

    private void EndMatchingLocked(Func<LeaseKey, bool> predicate)
    {
        foreach (var key in _owned.Keys.Where(predicate).ToArray())
        {
            EndOwnedLocked(key);
        }
    }

    private void EndOwnedLocked(LeaseKey key)
    {
        if (!_owned.Remove(key, out var owned))
        {
            return;
        }

        owned.Lease.Dispose();
    }

    private void ClearOwnedLeases()
    {
        lock (_sync)
        {
            foreach (var owned in _owned.Values)
            {
                owned.Lease.Dispose();
            }

            _owned.Clear();
            _activeTurns.Clear();
        }
    }

    private readonly record struct LeaseKey(string SessionId, string CorrelationId);

    private sealed record OwnedLease(
        CharacterPresentationCue Cue,
        ICharacterPresentationLease Lease);
}

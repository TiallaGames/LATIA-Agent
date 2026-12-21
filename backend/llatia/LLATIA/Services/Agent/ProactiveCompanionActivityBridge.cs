using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Events;
using LLATIA.Core.Automations;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Services.Agent;

public sealed class ProactiveCompanionActivityBridge : IHostedService, IAsyncDisposable
{
    private readonly IAgentEventBus _events;
    private readonly IProactiveCompanionService _proactive;
    private readonly HumanConversationTurnTracker _humanTurns;
    private readonly CancellationTokenSource _lifetime = new();
    private IAgentEventSubscription? _subscription;
    private Task? _pump;
    private bool _started;

    public ProactiveCompanionActivityBridge(
        IAgentEventBus events,
        IProactiveCompanionService proactive,
        HumanConversationTurnTracker humanTurns)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _proactive = proactive ?? throw new ArgumentNullException(nameof(proactive));
        _humanTurns = humanTurns ?? throw new ArgumentNullException(nameof(humanTurns));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started)
            return Task.CompletedTask;

        _started = true;
        _humanTurns.HumanActivityRecorded += OnHumanActivityRecorded;
        _subscription = _events.Subscribe();
        _pump = PumpAsync(_subscription, _lifetime.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started)
            return;

        _started = false;
        _humanTurns.HumanActivityRecorded -= OnHumanActivityRecorded;
        _lifetime.Cancel();
        if (_subscription is not null)
        {
            await _subscription.DisposeAsync().ConfigureAwait(false);
            _subscription = null;
        }

        if (_pump is not null)
        {
            try
            {
                await _pump.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
            {
            }

            _pump = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private void OnHumanActivityRecorded(
        object? sender,
        HumanConversationActivityEventArgs args)
    {
        var pending = _proactive.RecordUserActivityAsync(CancellationToken.None);
        if (!pending.IsCompletedSuccessfully)
            _ = ObserveStateWriteAsync(pending);
    }

    private async Task PumpAsync(
        IAgentEventSubscription subscription,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in subscription.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (IsProactive(item))
                    continue;

                if (item.Type == AgentEventType.MessageStart)
                {
                    var match = _humanTurns.MatchStart(item.SessionId, ReadTurnId(item.Payload));
                    if (match == HumanConversationTurnMatch.Human)
                    {
                        _ = await _proactive.RecordNormalConversationStartedAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (match == HumanConversationTurnMatch.Unmatched)
                    {
                        _ = await _proactive.InvalidateAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (item.Type == AgentEventType.MessageComplete)
                {
                    var match = _humanTurns.MatchComplete(item.SessionId, ReadTurnId(item.Payload));
                    if (match == HumanConversationTurnMatch.Human)
                    {
                        _ = await _proactive.RecordNormalConversationEndedAsync(
                                DateTimeOffset.UtcNow,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (match == HumanConversationTurnMatch.Unmatched)
                    {
                        _ = await _proactive.InvalidateAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                else if (IsInvalidateOnlyBoundary(item.Type))
                {
                    _ = await _proactive.InvalidateAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static bool IsInvalidateOnlyBoundary(AgentEventType type)
        => type == AgentEventType.SubagentSpawnRequested
           || type == AgentEventType.SubagentStart
           || type == AgentEventType.SubagentComplete
           || type == AgentEventType.ReplayCapture
           || type == AgentEventType.ReplayComplete;

    private static bool IsProactive(AgentEvent item)
    {
        if (item.Payload is not { ValueKind: JsonValueKind.Object } payload)
            return false;

        return payload.TryGetProperty("proactive", out var property)
               && property.ValueKind is JsonValueKind.True;
    }

    private static string? ReadTurnId(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } root)
            return null;

        foreach (var name in new[] { "message_id", "turn_id", "response_id", "id" })
        {
            if (!root.TryGetProperty(name, out var value))
                continue;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }

        return null;
    }

    private static async Task ObserveStateWriteAsync(
        ValueTask<ProactiveCompanionStateWriteResult> pending)
    {
        try
        {
            _ = await pending.ConfigureAwait(false);
        }
        catch
        {
        }
    }
}
